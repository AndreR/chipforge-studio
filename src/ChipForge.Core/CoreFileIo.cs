using System.Security.Cryptography;
using System.Text;

namespace ChipForge.Core;

/// <summary>
/// Shared atomic file I/O, retry-move, snapshot read, and SHA-256 helpers for Core and Tools.
/// </summary>
public static class CoreFileIo
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string ComputeFileSha256(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexStringLower(hash);
    }

    public static string? ComputeFileSha256OrNull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        return ComputeFileSha256(path);
    }

    public static void AtomicWriteText(string path, string content, bool normalizeLf = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string text = content;
        if (normalizeLf)
        {
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (!text.EndsWith('\n'))
                text += "\n";
        }

        string tmpPath = $"{fullPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tmpPath, text, Utf8NoBom);
            MoveWithRetry(tmpPath, fullPath);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    public static void MoveWithRetry(string sourcePath, string destPath)
    {
        const int maxAttempts = 12;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException or IOException) && attempt < maxAttempts)
            {
                Thread.Sleep(Math.Min(150, 25 * attempt));
            }
        }
    }

    public static MemoryStream OpenReadSnapshot(string path)
    {
        const int maxAttempts = 8;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var ms = new MemoryStream(fs.CanSeek && fs.Length <= int.MaxValue ? (int)fs.Length : 0);
                try
                {
                    fs.CopyTo(ms);
                    ms.Position = 0;
                    return ms;
                }
                catch
                {
                    ms.Dispose();
                    throw;
                }
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException or IOException) && attempt < maxAttempts)
            {
                Thread.Sleep(Math.Min(150, 20 * attempt));
            }
        }
    }

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp file.
        }
    }
}
