using System.Diagnostics;
using System.Text;

namespace ChipForge.Tests;

/// <summary>
/// Resolves an SF2 fixture from <c>CHIPFORGE_TEST_SF2</c> or synthesizes a minimal
/// self-contained SoundFont in a temporary file deleted on disposal.
/// </summary>
internal sealed class TestSf2Fixture : IDisposable
{
    private readonly bool _ownsTempFile;

    public string Path { get; }

    private TestSf2Fixture(string path, bool ownsTempFile)
    {
        Path = path;
        _ownsTempFile = ownsTempFile;
    }

    public void Dispose()
    {
        if (!_ownsTempFile)
            return;
        try
        {
            if (File.Exists(Path))
                File.Delete(Path);
        }
        catch
        {
            // Ignore transient test cleanup issues.
        }
    }

    public static TestSf2Fixture ResolveOrCreate(int[] gmPrograms, bool includeDrumBank = false)
    {
        string? envSf2 = Environment.GetEnvironmentVariable("CHIPFORGE_TEST_SF2");
        if (!string.IsNullOrWhiteSpace(envSf2))
        {
            if (!File.Exists(envSf2))
                Assert.Skip($"CHIPFORGE_TEST_SF2 path does not exist: {envSf2}");
            return new TestSf2Fixture(envSf2, ownsTempFile: false);
        }

        return new TestSf2Fixture(WriteMinimalTestSf2(gmPrograms, includeDrumBank), ownsTempFile: true);
    }

    public static string WriteMinimalTestSf2(int[] gmPrograms, bool includeDrumBank = false)
    {
        var progs = gmPrograms.Length > 0 ? gmPrograms.Distinct().OrderBy(p => p).ToArray() : [0];
        var presets = new List<(ushort Preset, ushort Bank, string Name)>(progs.Length + 1);
        foreach (int p in progs)
            presets.Add(((ushort)p, 0, $"Prog{p}"));
        if (includeDrumBank)
            presets.Add((0, 128, "DrumKit"));

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        static byte[] MakeChunk(string id, byte[] payload)
        {
            using var c = new MemoryStream();
            using var w = new BinaryWriter(c);
            w.Write(Encoding.ASCII.GetBytes(id));
            w.Write((uint)payload.Length);
            w.Write(payload);
            if ((payload.Length & 1) != 0) w.Write((byte)0);
            return c.ToArray();
        }
        static byte[] MakeList(string listType, byte[] body)
        {
            var payload = new byte[4 + body.Length];
            Encoding.ASCII.GetBytes(listType).CopyTo(payload, 0);
            body.CopyTo(payload, 4);
            return MakeChunk("LIST", payload);
        }
        static byte[] FixedName(string s)
        {
            var b = new byte[20];
            var ascii = Encoding.ASCII.GetBytes(s);
            Array.Copy(ascii, b, Math.Min(ascii.Length, 19));
            return b;
        }
        static byte[] Concat(params byte[][] parts)
        {
            var outBuf = new byte[parts.Sum(p => p.Length)];
            int off = 0;
            foreach (var p in parts) { p.CopyTo(outBuf, off); off += p.Length; }
            return outBuf;
        }

        byte[] info = Concat(
            MakeChunk("ifil", [2, 0, 1, 0]),
            MakeChunk("isng", Encoding.ASCII.GetBytes("EMU8000\0")),
            MakeChunk("INAM", Encoding.ASCII.GetBytes("TestSF2\0")));

        const int nSamp = 200;
        var smplMs = new MemoryStream((nSamp + 46) * 2);
        using (var sw = new BinaryWriter(smplMs))
        {
            for (int i = 0; i < nSamp; i++)
            {
                double v = Math.Sin((i / 50.0) * 2.0 * Math.PI);
                sw.Write((short)Math.Round(v * 16000.0));
            }
            for (int i = 0; i < 46; i++) sw.Write((short)0);
        }
        byte[] sdta = MakeChunk("smpl", smplMs.ToArray());

        var phdrMs = new MemoryStream();
        var pbagMs = new MemoryStream();
        var pgenMs = new MemoryStream();
        using (var pw = new BinaryWriter(phdrMs))
        using (var pbw = new BinaryWriter(pbagMs))
        using (var pgw = new BinaryWriter(pgenMs))
        {
            for (int i = 0; i < presets.Count; i++)
            {
                pw.Write(FixedName(presets[i].Name));
                pw.Write(presets[i].Preset);
                pw.Write(presets[i].Bank);
                pw.Write((ushort)i);        // bag index
                pw.Write(new byte[12]);

                pbw.Write((ushort)i);       // gen index
                pbw.Write((ushort)0);       // mod index

                pgw.Write((ushort)41);      // instrument oper
                pgw.Write((ushort)0);       // inst 0
            }
            pw.Write(FixedName("EOP"));
            pw.Write((ushort)0);
            pw.Write((ushort)0);
            pw.Write((ushort)presets.Count);
            pw.Write(new byte[12]);

            pbw.Write((ushort)presets.Count);
            pbw.Write((ushort)0);

            pgw.Write((ushort)0);
            pgw.Write((ushort)0);
        }

        var instMs = new MemoryStream();
        using (var iw = new BinaryWriter(instMs))
        {
            iw.Write(FixedName("TestInst")); iw.Write((ushort)0);
            iw.Write(FixedName("EOI")); iw.Write((ushort)1);
        }
        var ibagMs = new MemoryStream();
        using (var ibw = new BinaryWriter(ibagMs))
        {
            ibw.Write((ushort)0); ibw.Write((ushort)0);
            ibw.Write((ushort)3); ibw.Write((ushort)0);
        }
        var igenMs = new MemoryStream();
        using (var igw = new BinaryWriter(igenMs))
        {
            igw.Write((ushort)54); igw.Write((ushort)1);  // sampleModes = loop
            igw.Write((ushort)58); igw.Write((ushort)69); // overridingRootKey = 69
            igw.Write((ushort)53); igw.Write((ushort)0);  // sampleID = 0
            igw.Write((ushort)0); igw.Write((ushort)0);
        }
        var shdrMs = new MemoryStream();
        using (var shw = new BinaryWriter(shdrMs))
        {
            shw.Write(FixedName("Sine"));
            shw.Write((uint)0);
            shw.Write((uint)nSamp);
            shw.Write((uint)0);
            shw.Write((uint)nSamp);
            shw.Write((uint)22050);
            shw.Write((byte)69);
            shw.Write((sbyte)0);
            shw.Write((ushort)0);
            shw.Write((ushort)1);
            shw.Write(new byte[46]);
        }

        byte[] pdta = Concat(
            MakeChunk("phdr", phdrMs.ToArray()),
            MakeChunk("pbag", pbagMs.ToArray()),
            MakeChunk("pmod", new byte[10]),
            MakeChunk("pgen", pgenMs.ToArray()),
            MakeChunk("inst", instMs.ToArray()),
            MakeChunk("ibag", ibagMs.ToArray()),
            MakeChunk("imod", new byte[10]),
            MakeChunk("igen", igenMs.ToArray()),
            MakeChunk("shdr", shdrMs.ToArray()));

        byte[] body = Concat(
            Encoding.ASCII.GetBytes("sfbk"),
            MakeList("INFO", info),
            MakeList("sdta", sdta),
            MakeList("pdta", pdta));

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write((uint)body.Length);
        bw.Write(body);

        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"chipforge_test_{Guid.NewGuid():N}.sf2");
        File.WriteAllBytes(path, ms.ToArray());
        return path;
    }
}

/// <summary>
/// Shared launcher for <c>ChipForge.Tools</c> supporting both Debug and Release test runs.
/// </summary>
internal static class TestToolsRunner
{
    public static string FindToolsExe()
    {
        string baseDir = AppContext.BaseDirectory;
        string exeName = OperatingSystem.IsWindows() ? "ChipForge.Tools.exe" : "ChipForge.Tools";
#if DEBUG
        string[] configs = ["Debug", "Release"];
#else
        string[] configs = ["Release", "Debug"];
#endif
        string? dir = baseDir;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            foreach (string config in configs)
            {
                string candidate = Path.Combine(dir, "tools", "ChipForge.Tools", "bin", config, "net10.0", exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException($"Could not locate {exeName} ({string.Join('/', configs)}) from {baseDir}");
    }

    public static (int ExitCode, string Stdout, string Stderr) RunTools(params string[] args)
    {
        var psi = new ProcessStartInfo(FindToolsExe())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ChipForge.Tools");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }
}
