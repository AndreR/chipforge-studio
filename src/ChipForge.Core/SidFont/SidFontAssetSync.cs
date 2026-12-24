using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace ChipForge.Core.SidFont;

/// <summary>
/// Content-addressed visual asset bundle codec (<c>SDFB</c> v1: Deflate-compressed Paeth-filtered records keyed by raw SHA-256)
/// and anonymous HTTPS release sync for public GitHub Release Assets.
/// </summary>
public static class SidFontAssetSync
{
    public const string DefaultRepoSlug = "AndreR/chipforge-studio";
    public static ReadOnlySpan<byte> BundleMagic => "SDFB"u8;
    public const ushort BundleFormatVersion = 1;
    public const int BundleHeaderSize = 12; // 4 magic + 2 version + 2 reserved + 4 count

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ChipForgeStudio/0.2");
        return client;
    }

    public static bool IsValidRepoSlug(string? repoSlug)
    {
        if (string.IsNullOrWhiteSpace(repoSlug))
            return false;
        string[] parts = repoSlug.Split('/');
        if (parts.Length != 2)
            return false;
        return IsSlugPart(parts[0]) && IsSlugPart(parts[1]);
    }

    private static bool IsSlugPart(string part)
    {
        if (string.IsNullOrEmpty(part) || part.Length > 100 || part is "." or "..")
            return false;
        foreach (char c in part)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                return false;
        }
        return true;
    }

    public static string ResolveSafeStoreRecordPath(string fullStoreDir, string hash)
    {
        if (!SidFontManifest.IsValidSha256Hex(hash))
            throw new InvalidDataException($"Invalid visual SHA-256 digest '{hash}'.");

        string lower = hash.ToLowerInvariant();
        string fullStore = EnsureTrailingSeparator(Path.GetFullPath(fullStoreDir));
        string candidate = Path.GetFullPath(Path.Combine(fullStore, $"{lower}.bin"));
        if (!candidate.StartsWith(fullStore, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Visual hash path escapes store directory: '{hash}'.");
        return candidate;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    public static string BuildReleaseAssetUrl(string releaseTag, string bundleFile, string repoSlug = DefaultRepoSlug)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseTag);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleFile);
        if (!IsValidRepoSlug(repoSlug))
            throw new ArgumentException($"Invalid GitHub repository slug '{repoSlug}' (expected 'owner/repo').", nameof(repoSlug));
        return $"https://github.com/{repoSlug}/releases/download/{Uri.EscapeDataString(releaseTag)}/{Uri.EscapeDataString(bundleFile)}";
    }

    public static List<string> FindMissingHashes(string visualStoreDir, IEnumerable<string> requiredHashes)
    {
        string fullStore = Path.GetFullPath(visualStoreDir);
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in requiredHashes)
        {
            string h = (raw ?? string.Empty).Trim().ToLowerInvariant();
            string recPath = ResolveSafeStoreRecordPath(fullStore, h);
            if (!seen.Add(h))
                continue;
            if (!File.Exists(recPath))
                missing.Add(h);
        }
        return missing;
    }

    /// <summary>
    /// Packs the specified content-addressed raw records from <paramref name="visualStoreDir"/> into a single
    /// deterministic <c>SDFB</c> v1 Deflate(SmallestSize)+Paeth bundle and returns its lowercase SHA-256 digest.
    /// </summary>
    public static string CreateBundle(
        string visualStoreDir,
        IEnumerable<string> hashes,
        string outputBundlePath,
        CompressionLevel compressionLevel = CompressionLevel.SmallestSize)
    {
        string fullStore = Path.GetFullPath(visualStoreDir);
        string fullOut = Path.GetFullPath(outputBundlePath);
        string? outDir = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var sortedHashes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string raw in hashes)
        {
            string h = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (!SidFontManifest.IsValidSha256Hex(h))
                throw new InvalidDataException($"Invalid visual SHA-256 digest '{raw}'.");
            sortedHashes.Add(h);
        }

        string tmpPath = $"{fullOut}.tmp.{Guid.NewGuid():N}";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var ds = new DeflateStream(fs, compressionLevel, leaveOpen: false))
            {
                Span<byte> header = stackalloc byte[BundleHeaderSize];
                BundleMagic.CopyTo(header[..4]);
                BinaryPrimitives.WriteUInt16LittleEndian(header[4..6], BundleFormatVersion);
                BinaryPrimitives.WriteUInt16LittleEndian(header[6..8], 0);
                BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], (uint)sortedHashes.Count);
                ds.Write(header);

                byte[] hashBytes = new byte[32];
                byte[] encoded = ArrayPool<byte>.Shared.Rent(SidFontVisualRecord.RecordSize);
                try
                {
                    foreach (string h in sortedHashes)
                    {
                        string recPath = ResolveSafeStoreRecordPath(fullStore, h);
                        if (!File.Exists(recPath))
                            throw new FileNotFoundException($"Visual record missing in store: '{recPath}'", recPath);

                        SidFontVisualRecord rec;
                        using (var rfs = File.OpenRead(recPath))
                            rec = SidFontVisuals.ReadRawRecord(rfs);

                        string actualHash = SidFontVisuals.ComputeRecordSha256(rec);
                        if (!string.Equals(actualHash, h, StringComparison.Ordinal))
                            throw new InvalidDataException($"Corrupt visual record '{recPath}': expected SHA-256 {h}, got {actualHash}.");

                        Convert.FromHexString(h, hashBytes, out _, out int written);
                        if (written != 32)
                            throw new InvalidDataException($"Invalid SHA-256 hex length for '{h}'.");

                        SidFontVisuals.EncodeRecordPaeth(rec, encoded.AsSpan(0, SidFontVisualRecord.RecordSize));
                        ds.Write(hashBytes, 0, 32);
                        ds.Write(encoded, 0, SidFontVisualRecord.RecordSize);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(encoded);
                }
            }

            File.Move(tmpPath, fullOut, overwrite: true);
            return ComputeFileSha256(fullOut);
        }
        catch
        {
            TryDelete(tmpPath);
            throw;
        }
    }

    /// <summary>
    /// Extracts a <c>SDFB</c> v1 bundle into <paramref name="visualStoreDir"/>, verifying each record's canonical SHA-256
    /// (including pre-existing cached files, replacing corrupted entries).
    /// </summary>
    public static int ExtractBundle(string bundlePath, string visualStoreDir)
    {
        string fullBundle = Path.GetFullPath(bundlePath);
        string fullStore = Path.GetFullPath(visualStoreDir);
        Directory.CreateDirectory(fullStore);

        using var fs = File.OpenRead(fullBundle);
        using var ds = new DeflateStream(fs, CompressionMode.Decompress, leaveOpen: false);

        Span<byte> header = stackalloc byte[BundleHeaderSize];
        ReadExact(ds, header, "SDFB bundle header");
        if (!header[..4].SequenceEqual(BundleMagic))
            throw new InvalidDataException("Invalid visual bundle magic (expected 'SDFB').");
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header[4..6]);
        if (version != BundleFormatVersion)
            throw new InvalidDataException($"Unsupported visual bundle version {version} (expected {BundleFormatVersion}).");

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
        const uint maxRecords = 200_000;
        if (count > maxRecords)
            throw new InvalidDataException($"Visual bundle declares {count} records (exceeds limit {maxRecords}).");

        byte[] hashBuf = new byte[32];
        byte[] encoded = ArrayPool<byte>.Shared.Rent(SidFontVisualRecord.RecordSize);
        int writtenCount = 0;
        try
        {
            for (uint i = 0; i < count; i++)
            {
                ReadExact(ds, hashBuf, "SDFB record hash");
                ReadExact(ds, encoded.AsSpan(0, SidFontVisualRecord.RecordSize), "SDFB record payload");

                string expectedHash = Convert.ToHexStringLower(hashBuf);
                string dstPath = ResolveSafeStoreRecordPath(fullStore, expectedHash);
                if (File.Exists(dstPath))
                {
                    try
                    {
                        using var existingFs = File.OpenRead(dstPath);
                        var existingRec = SidFontVisuals.ReadRawRecord(existingFs);
                        if (string.Equals(SidFontVisuals.ComputeRecordSha256(existingRec), expectedHash, StringComparison.Ordinal))
                            continue;
                    }
                    catch
                    {
                        // Existing cached record is truncated or unreadable; overwrite below after verifying bundle record.
                    }
                }

                var rec = SidFontVisuals.DecodeRecordPaeth(encoded.AsSpan(0, SidFontVisualRecord.RecordSize));
                string actualHash = SidFontVisuals.ComputeRecordSha256(rec);
                if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
                    throw new InvalidDataException($"SHA-256 mismatch extracting record {i}: expected {expectedHash}, got {actualHash}.");

                string tmpRec = $"{dstPath}.tmp.{Guid.NewGuid():N}";
                try
                {
                    using (var rfs = new FileStream(tmpRec, FileMode.Create, FileAccess.Write, FileShare.None))
                        SidFontVisuals.WriteRawRecord(rfs, rec);
                    File.Move(tmpRec, dstPath, overwrite: true);
                    writtenCount++;
                }
                catch
                {
                    TryDelete(tmpRec);
                    throw;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(encoded);
        }
        return writtenCount;
    }

    public static async Task<int> SyncFromLockAsync(
        SidFontVisualLock lockObj,
        string visualStoreDir,
        string repoSlug = DefaultRepoSlug,
        string? localBundleOverridePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lockObj);
        if (lockObj.VisualHashes.Count == 0)
            return 0;

        var missing = FindMissingHashes(visualStoreDir, lockObj.VisualHashes);
        if (missing.Count == 0)
            return 0;

        string? bundleToExtract = localBundleOverridePath;
        bool deleteTemp = false;
        try
        {
            if (string.IsNullOrWhiteSpace(bundleToExtract))
            {
                if (string.IsNullOrWhiteSpace(lockObj.ReleaseTag) || string.IsNullOrWhiteSpace(lockObj.BundleFile))
                    throw new InvalidOperationException(
                        $"Missing {missing.Count} visual record(s) in '{visualStoreDir}', and visuals.lock.json has no release_tag/bundle_file configured.");
                if (!SidFontManifest.IsValidSha256Hex(lockObj.BundleSha256))
                    throw new InvalidDataException(
                        "visuals.lock.json must specify a valid 64-char SHA-256 bundle_sha256 for remote downloads.");

                string url = BuildReleaseAssetUrl(lockObj.ReleaseTag, lockObj.BundleFile, repoSlug);
                bundleToExtract = Path.Combine(Path.GetTempPath(), $"chipforge_vis_{Guid.NewGuid():N}.sdfvb");
                deleteTemp = true;

                using var resp = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"Failed to download visual bundle '{url}': HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}.");

                await using (var remote = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var local = new FileStream(bundleToExtract, FileMode.Create, FileAccess.Write, FileShare.None))
                    await remote.CopyToAsync(local, cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(lockObj.BundleSha256))
            {
                string expectedSha = lockObj.BundleSha256.Trim().ToLowerInvariant();
                if (!SidFontManifest.IsValidSha256Hex(expectedSha))
                    throw new InvalidDataException($"Invalid bundle_sha256 in visuals.lock.json: '{lockObj.BundleSha256}'.");
                string actual = ComputeFileSha256(bundleToExtract);
                if (!string.Equals(actual, expectedSha, StringComparison.Ordinal))
                    throw new InvalidDataException($"Visual bundle SHA-256 mismatch: expected {expectedSha}, got {actual}.");
            }

            int extracted = ExtractBundle(bundleToExtract, visualStoreDir);
            var stillMissing = FindMissingHashes(visualStoreDir, lockObj.VisualHashes);
            if (stillMissing.Count > 0)
                throw new InvalidDataException($"Visual bundle did not contain {stillMissing.Count} required record(s) (first missing: {stillMissing[0]}).");

            return extracted;
        }
        finally
        {
            if (deleteTemp && !string.IsNullOrEmpty(bundleToExtract))
                TryDelete(bundleToExtract);
        }
    }

    public static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexStringLower(hash);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp file.
        }
    }

    private static void ReadExact(Stream stream, Span<byte> dest, string context)
    {
        int total = 0;
        while (total < dest.Length)
        {
            int n = stream.Read(dest[total..]);
            if (n <= 0)
                throw new EndOfStreamException($"Unexpected end of stream while reading {context}.");
            total += n;
        }
    }
}
