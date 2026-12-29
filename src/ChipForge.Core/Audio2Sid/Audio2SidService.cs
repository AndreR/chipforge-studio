using System.Diagnostics;
using System.Text;

namespace ChipForge.Core.Audio2Sid;

public sealed record Audio2SidExtractResult(
    string AudioPath,
    string WorkDir,
    string TranscribedMidiPath,
    string? AudioRefsPath,
    AudioRefMap? RefMap);

/// <summary>
/// Runs <c>tools/audio2sid_proto.py</c> inside <c>.venv-audio2sid</c> (with <c>PYTHONNOUSERSITE=1</c>)
/// to separate stems, transcribe beat/MIDI, and extract original-audio reference snippets (<c>audio_refs.json</c>).
/// </summary>
public static class Audio2SidService
{
    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".flac", ".wav"
    };

    public static bool IsSupportedAudioFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return SupportedAudioExtensions.Contains(Path.GetExtension(path));
    }

    public static string ResolvePythonExecutable(string? explicitPython = null)
        => ResolvePythonExecutable(explicitPython, [Environment.CurrentDirectory, AppContext.BaseDirectory]);

    internal static string ResolvePythonExecutable(string? explicitPython, IEnumerable<string> venvSearchRoots)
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

        foreach (string start in venvSearchRoots)
        {
            string? found = FindUpwards(start, relVenv);
            if (found is not null)
                return found;
        }

        return ExternalTools.ResolveExecutable(null, "AUDIO2SID_PYTHON", "python");
    }

    public static string ResolveProtoScriptPath(string? explicitScript = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitScript))
        {
            if (!File.Exists(explicitScript))
                throw new FileNotFoundException($"Audio2Sid script not found: '{explicitScript}'", explicitScript);
            return Path.GetFullPath(explicitScript);
        }

        string rel = Path.Combine("tools", "audio2sid_proto.py");
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            string? found = FindUpwards(start, rel);
            if (found is not null)
                return found;
        }

        throw new FileNotFoundException("Could not locate 'tools/audio2sid_proto.py'.");
    }

    public static async Task<Audio2SidExtractResult> ExtractMidiAndRefsAsync(
        string audioPath,
        Action<string>? onStatus = null,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        string fullAudioPath = Path.GetFullPath(audioPath);
        if (!File.Exists(fullAudioPath))
            throw new FileNotFoundException($"Audio file not found: '{fullAudioPath}'", fullAudioPath);

        string pythonExe = ResolvePythonExecutable();
        string scriptPath = ResolveProtoScriptPath();

        string workDir = Path.Combine(Path.GetTempPath(), $"chipforge_audio2sid_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        onStatus?.Invoke("Separating stems...");
        onLog?.Invoke($"[Audio2Sid] {Path.GetFileName(fullAudioPath)} -> {workDir}");

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["PYTHONNOUSERSITE"] = "1";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("--input");
        psi.ArgumentList.Add(fullAudioPath);
        psi.ArgumentList.Add("--out-dir");
        psi.ArgumentList.Add(workDir);

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var outputBuf = new StringBuilder();
        var sync = new object();

        void HandleLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (sync) outputBuf.AppendLine(line);
            onLog?.Invoke($"[Audio2Sid] {line}");

            if (line.Contains("demucs", StringComparison.OrdinalIgnoreCase)
                || line.Contains("separat", StringComparison.OrdinalIgnoreCase)
                || line.Contains("stem", StringComparison.OrdinalIgnoreCase))
            {
                onStatus?.Invoke("Separating stems...");
            }
            else if (line.Contains("beat", StringComparison.OrdinalIgnoreCase)
                || line.Contains("transcrib", StringComparison.OrdinalIgnoreCase)
                || line.Contains("midi", StringComparison.OrdinalIgnoreCase))
            {
                onStatus?.Invoke("Transcribing beat & MIDI...");
            }
            else if (line.Contains("ref", StringComparison.OrdinalIgnoreCase)
                || line.Contains("snippet", StringComparison.OrdinalIgnoreCase)
                || line.Contains("extract", StringComparison.OrdinalIgnoreCase))
            {
                onStatus?.Invoke("Extracting audio references...");
            }
        }

        proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
        proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);

        if (!proc.Start())
            throw new InvalidOperationException($"Failed to start '{pythonExe}'.");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        if (proc.ExitCode != 0)
        {
            string tail;
            lock (sync) tail = outputBuf.ToString().Trim();
            throw new InvalidOperationException(
                $"audio2sid_proto.py exited with code {proc.ExitCode}.\n{tail}");
        }

        string midiPath = Path.Combine(workDir, "transcribed.mid");
        if (!File.Exists(midiPath))
        {
            midiPath = Directory.GetFiles(workDir, "*.mid").FirstOrDefault()
                ?? Directory.GetFiles(workDir, "*.midi").FirstOrDefault()
                ?? throw new FileNotFoundException($"Expected transcribed MIDI in '{workDir}'.", midiPath);
        }

        string refsPath = Path.Combine(workDir, "audio_refs.json");
        AudioRefMap? refMap = null;
        if (File.Exists(refsPath))
        {
            onStatus?.Invoke("Original-Referenzen laden...");
            refMap = AudioRefMap.Load(refsPath);
        }

        return new Audio2SidExtractResult(
            fullAudioPath,
            workDir,
            midiPath,
            File.Exists(refsPath) ? refsPath : null,
            refMap);
    }

    private static string? FindUpwards(string startDir, string relativePath)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(startDir));
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
            dir = dir.Parent;
        }
        return null;
    }
}
