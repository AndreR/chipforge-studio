using ChipForge.Core;
using ChipForge.Core.Audio2Sid;

namespace ChipForge.Tools.Commands;

/// <summary>
/// End-to-end Audio-to-SID pipeline: invokes <c>tools/audio2sid_proto.py</c> to extract
/// <c>transcribed.mid</c> and <c>audio_refs.json</c> into a work directory, then runs
/// <see cref="ConversionPipeline.Convert"/> with direct-audio autotuning and optional
/// <c>--sidfont</c> fallback.
/// </summary>
public static class Audio2SidCommand
{
    public static int Run(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        string? inAudioPath = null;
        string? outPath = null;
        var sidFontPaths = new List<string>();
        int numSids = 1;
        SidChipModel chip = SidChipModel.Mos8580;
        AutotuneEffort? effort = null;
        string? pythonExplicit = null;
        string? scriptExplicit = null;
        string? workDirExplicit = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => (i + 1 < args.Length) ? args[++i] : throw new ArgumentException($"Missing value for {a}");

            switch (a)
            {
                case "-i":
                case "--in":
                    inAudioPath = Next();
                    break;
                case "-o":
                case "--out":
                case "--output":
                    outPath = Next();
                    break;
                case "--sidfont":
                    sidFontPaths.Add(Next());
                    break;
                case "--sids":
                case "--num-sids":
                    numSids = int.Parse(Next());
                    break;
                case "--dual-sid":
                    numSids = 2;
                    break;
                case "--triple-sid":
                    numSids = 3;
                    break;
                case "--chip":
                case "--model":
                case "--sid-model":
                    chip = OptionEnumExtensions.ParseSidChipModel(Next());
                    break;
                case "--effort":
                case "--autotune-effort":
                    effort = SearchOptionsPresets.Parse(Next());
                    break;
                case "--python":
                    pythonExplicit = Next();
                    break;
                case "--script":
                    scriptExplicit = Next();
                    break;
                case "--work-dir":
                    workDirExplicit = Next();
                    break;
                default:
                    if (!a.StartsWith('-'))
                    {
                        if (string.IsNullOrWhiteSpace(inAudioPath))
                            inAudioPath = a;
                        else if (string.IsNullOrWhiteSpace(outPath))
                            outPath = a;
                    }
                    else
                    {
                        throw new ArgumentException($"Unknown option '{a}' in audio2sid command.");
                    }
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(inAudioPath))
            throw new ArgumentException("Input audio path is required (--in <audio>).");

        string fullAudioPath = Path.GetFullPath(inAudioPath);
        if (!File.Exists(fullAudioPath))
            throw new FileNotFoundException($"Input audio file not found: '{fullAudioPath}'", fullAudioPath);

        string pythonExe = ResolvePythonExecutable(pythonExplicit);
        string scriptPath = ResolveProtoScriptPath(scriptExplicit);

        string resolvedOut = string.IsNullOrWhiteSpace(outPath)
            ? Path.ChangeExtension(fullAudioPath, ".sng")
            : Path.GetFullPath(outPath);

        bool deleteWorkDir = string.IsNullOrWhiteSpace(workDirExplicit);
        string workDir = deleteWorkDir
            ? Path.Combine(Path.GetTempPath(), $"chipforge_audio2sid_{Guid.NewGuid():N}")
            : Path.GetFullPath(workDirExplicit!);
        Directory.CreateDirectory(workDir);

        try
        {
            Console.WriteLine($"[audio2sid] Extracting MIDI + audio refs via '{Path.GetFileName(scriptPath)}'...");
            var (rc, output) = ExternalTools.RunProcess(
                pythonExe,
                [scriptPath, "--input", fullAudioPath, "--out-dir", workDir],
                Path.GetDirectoryName(scriptPath));

            if (!string.IsNullOrWhiteSpace(output))
                Console.WriteLine(output);

            if (rc != 0)
            {
                Console.Error.WriteLine($"Error: audio2sid_proto.py failed with exit code {rc}.");
                return rc;
            }

            string midiPath = Path.Combine(workDir, "transcribed.mid");
            if (!File.Exists(midiPath))
            {
                midiPath = Directory.GetFiles(workDir, "*.mid").FirstOrDefault()
                    ?? Directory.GetFiles(workDir, "*.midi").FirstOrDefault()
                    ?? throw new FileNotFoundException($"Expected transcribed MIDI in '{workDir}' (transcribed.mid).", midiPath);
            }

            string refsPath = Path.Combine(workDir, "audio_refs.json");
            AudioRefMap? loadedRefs = File.Exists(refsPath) ? AudioRefMap.Load(refsPath) : null;
            if (loadedRefs is null)
                Console.WriteLine("[audio2sid] Warning: audio_refs.json not produced; falling back to default/SidFont autotuning.");

            var opts = new ConversionOptions
            {
                MidiPath = midiPath,
                SngPath = resolvedOut,
                SidFontPath = sidFontPaths.Count > 0 ? string.Join(";", sidFontPaths) : null,
                AudioRefMap = loadedRefs,
                AudioRefMapPath = File.Exists(refsPath) ? refsPath : null,
                Autotune = true,
                AutotuneEffort = effort,
                NumSids = Math.Clamp(numSids, 1, 3),
                SidModel = chip,
            };

            var res = new ConversionPipeline().Convert(opts);
            Console.WriteLine($"  -> SNG: {res.SngPath}");
            if (res.SidPath is not null)
                Console.WriteLine($"  -> SID: {res.SidPath} ({res.RelocatedBytes} B)");
            if (res.Zx02Path is not null)
                Console.WriteLine($"  -> ZX02: {res.Zx02Path} ({res.Zx02Bytes} B)");
            return 0;
        }
        finally
        {
            if (deleteWorkDir)
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        }
    }

    internal static string ResolvePythonExecutable(string? explicitPython)
    {
        if (!string.IsNullOrWhiteSpace(explicitPython))
        {
            if (!File.Exists(explicitPython))
                throw new FileNotFoundException($"Python executable not found: '{explicitPython}'", explicitPython);
            return Path.GetFullPath(explicitPython);
        }

        string relVenv = OperatingSystem.IsWindows()
            ? Path.Combine(".venv-audio2sid", "Scripts", "python.exe")
            : Path.Combine(".venv-audio2sid", "bin", "python");

        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            string? found = FindUpwards(start, relVenv);
            if (found is not null)
                return found;
        }

        return ExternalTools.ResolveExecutable(null, "AUDIO2SID_PYTHON", "python");
    }

    internal static string ResolveProtoScriptPath(string? explicitScript = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitScript))
        {
            if (!File.Exists(explicitScript))
                throw new FileNotFoundException($"audio2sid script not found: '{explicitScript}'", explicitScript);
            return Path.GetFullPath(explicitScript);
        }

        string relScript = Path.Combine("tools", "audio2sid_proto.py");
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            string? found = FindUpwards(start, relScript);
            if (found is not null)
                return found;
        }

        throw new FileNotFoundException(
            "Could not locate 'tools/audio2sid_proto.py' in current or parent directories.",
            relScript);
    }

    private static string? FindUpwards(string startDir, string relativePath)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(startDir));
        for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
        {
            string cand = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(cand))
                return cand;
        }
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: ChipForge.Tools audio2sid --in <audio> [--out <out.sng|out.sid>] [options]

            Options:
              --in <audio>           Input audio file (MP3/OGG/FLAC/WAV)
              --out <sng|sid>        Output .sng or .sid path
              --sidfont <path>       Optional fallback .sidfont pack (repeatable or ';' separated)
              --sids 1|2|3           Number of SID chips (default: 1)
              --chip 8580|6581       Target SID chip model (default: 8580)
              --effort fast|normal|thorough
                                     Autotune effort preset
              --python <exe>         Optional Python executable (auto-detects .venv-audio2sid\Scripts\python.exe)
              --work-dir <dir>       Optional persistent work directory for transcribed.mid + audio_refs.json
            """);
    }
}
