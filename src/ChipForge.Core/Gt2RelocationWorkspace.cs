namespace ChipForge.Core;

/// <summary>
/// Manages unique temporary <c>.sng</c>/<c>.bin</c>/<c>.sid</c>/<c>.zx02</c> relocation files
/// inside a target output directory and guarantees deterministic cleanup on disposal.
/// </summary>
internal sealed class Gt2RelocationWorkspace : IDisposable
{
    public string OutDir { get; }
    public string SngName { get; }
    public string SidName { get; }
    public string BinName { get; }
    public string Zx02Name { get; }
    public string SngPath { get; }
    public string SidPath { get; }
    public string BinPath { get; }
    public string Zx02Path { get; }

    public Gt2RelocationWorkspace(string outDir, string prefix, byte[] sngBytes)
    {
        OutDir = outDir;
        Directory.CreateDirectory(outDir);

        string uid = $"{prefix}{Environment.ProcessId & 0xFFFF:x4}_{Guid.NewGuid():N}"[..16];
        SngName = uid + ".sng";
        SidName = uid + ".sid";
        BinName = uid + ".bin";
        Zx02Name = uid + ".zx02";
        SngPath = Path.Combine(outDir, SngName);
        SidPath = Path.Combine(outDir, SidName);
        BinPath = Path.Combine(outDir, BinName);
        Zx02Path = Path.Combine(outDir, Zx02Name);

        File.WriteAllBytes(SngPath, sngBytes);
    }

    public static bool HasValidBinaryOutput(string path, out int size)
    {
        if (File.Exists(path))
        {
            long len = new FileInfo(path).Length;
            if (len > 0)
            {
                size = (int)len;
                return true;
            }
        }
        size = 0;
        return false;
    }

    public static bool TryValidatePsidOrRsidHeader(
        byte[] sidBytes,
        bool allowRsid,
        out string? errorReason)
    {
        if (sidBytes.Length < Gt2Constants.PsidHeaderMinBytes)
        {
            errorReason = $"produced invalid/empty .sid ({sidBytes.Length} B)";
            return false;
        }

        bool validMagic = (sidBytes[0] == (byte)'P' || (allowRsid && sidBytes[0] == (byte)'R'))
            && sidBytes[1] == (byte)'S'
            && sidBytes[2] == (byte)'I'
            && sidBytes[3] == (byte)'D';

        if (!validMagic)
        {
            errorReason = allowRsid ? "invalid PSID/RSID header" : "invalid PSID output header";
            return false;
        }

        errorReason = null;
        return true;
    }

    public void Dispose()
    {
        foreach (string path in new[] { SngPath, SidPath, BinPath, Zx02Path })
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
