using System.Net;
using System.Net.Sockets;
using System.Text;
using ChipForge.Core;
using ChipForge.Core.Audio2Sid;

namespace ChipForge.Tests;

[CollectionDefinition("Audio2SidEnv", DisableParallelization = true)]
public sealed class Audio2SidEnvCollection { }

[Collection("Audio2SidEnv")]
public sealed class Audio2SidServiceAndClientTests : IDisposable
{
    private readonly string _tempDir;

    public Audio2SidServiceAndClientTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_A2SClient_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup issues.
        }
    }

    [Theory]
    [InlineData("song.mp3", true)]
    [InlineData("SONG.OGG", true)]
    [InlineData("track.FlAc", true)]
    [InlineData("path/to/clip.wav", true)]
    [InlineData("song.mid", false)]
    [InlineData("song.sng", false)]
    [InlineData("noext", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsSupportedAudioFile_ValidatesExtensionsCaseInsensitively(string? path, bool expected)
    {
        Assert.Equal(expected, Audio2SidService.IsSupportedAudioFile(path));
    }

    [Fact]
    public void ResolvePythonExecutable_And_ResolveProtoScriptPath_HandleExplicitMissingAndRepoPaths()
    {
        string dummyPy = Path.Combine(_tempDir, "python_stub.exe");
        File.WriteAllBytes(dummyPy, []);
        Assert.Equal(Path.GetFullPath(dummyPy), Audio2SidService.ResolvePythonExecutable(dummyPy));

        string missingPy = Path.Combine(_tempDir, "missing_python.exe");
        Assert.Throws<FileNotFoundException>(() => Audio2SidService.ResolvePythonExecutable(missingPy));

        string dummyScript = Path.Combine(_tempDir, "proto.py");
        File.WriteAllText(dummyScript, "print('ok')");
        Assert.Equal(Path.GetFullPath(dummyScript), Audio2SidService.ResolveProtoScriptPath(dummyScript));

        string missingScript = Path.Combine(_tempDir, "missing_proto.py");
        Assert.Throws<FileNotFoundException>(() => Audio2SidService.ResolveProtoScriptPath(missingScript));

        // Upwards resolution from repo finds tools/audio2sid_proto.py
        string resolvedRepoScript = Audio2SidService.ResolveProtoScriptPath();
        Assert.True(File.Exists(resolvedRepoScript));
        Assert.EndsWith("audio2sid_proto.py", resolvedRepoScript, StringComparison.OrdinalIgnoreCase);

        // Env-var fallback resolution via AUDIO2SID_PYTHON without .venv-audio2sid shadowing
        string? prevPy = Environment.GetEnvironmentVariable("AUDIO2SID_PYTHON");
        try
        {
            Environment.SetEnvironmentVariable("AUDIO2SID_PYTHON", dummyPy);
            string resolved = Audio2SidService.ResolvePythonExecutable(null, []);
            Assert.Equal(Path.GetFullPath(dummyPy), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUDIO2SID_PYTHON", prevPy);
        }
    }

    [Fact]
    public async Task ExtractMidiAndRefsAsync_ThrowsFileNotFound_WhenAudioMissing()
    {
        string missingAudio = Path.Combine(_tempDir, "missing.wav");
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            Audio2SidService.ExtractMidiAndRefsAsync(missingAudio, ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractMidiAndRefsAsync_ThrowsInvalidOperationOnNonZeroExit_AndHandlesCancellation()
    {
        string dummyWav = Path.Combine(_tempDir, "input.wav");
        File.WriteAllBytes(dummyWav, [0x52, 0x49, 0x46, 0x46]); // invalid/stub header

        string? prevPy = Environment.GetEnvironmentVariable("AUDIO2SID_PYTHON");
        try
        {
            // Point AUDIO2SID_PYTHON at ChipForge.Tools.exe so subprocess launches cleanly and exits non-zero fast
            // without needing Python dependencies installed.
            Environment.SetEnvironmentVariable("AUDIO2SID_PYTHON", TestToolsRunner.FindToolsExe());

            var statuses = new List<string>();
            var logs = new List<string>();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Audio2SidService.ExtractMidiAndRefsAsync(
                    dummyWav,
                    statuses.Add,
                    logs.Add,
                    TestContext.Current.CancellationToken));

            Assert.Contains("exited with code", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Separating stems...", statuses);
            Assert.NotEmpty(logs);

            // Cancelled token cancels WaitForExitAsync and kills the spawned process tree
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Audio2SidService.ExtractMidiAndRefsAsync(dummyWav, ct: cts.Token));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUDIO2SID_PYTHON", prevPy);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Ultimate64Client_ThrowsArgumentException_OnEmptyHost(string? badHost)
    {
        string sidPath = Path.Combine(_tempDir, "song.sid");
        File.WriteAllBytes(sidPath, [0x50, 0x53, 0x49, 0x44]);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Ultimate64Client.PlaySidOrPrgAsync(badHost!, sidPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Ultimate64Client_ThrowsFileNotFound_WhenFileMissing()
    {
        string missingSid = Path.Combine(_tempDir, "missing.sid");
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            Ultimate64Client.PlaySidOrPrgAsync("127.0.0.1", missingSid, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Ultimate64Client_PostsToCorrectEndpoint_AndThrowsOnHttpError()
    {
        string prgPath = Path.Combine(_tempDir, "test.prg");
        File.WriteAllBytes(prgPath, [0x01, 0x08, 0x00]);
        string sidPath = Path.Combine(_tempDir, "test.sid");
        File.WriteAllBytes(sidPath, [0x50, 0x53, 0x49, 0x44]);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        async Task<string> AcceptOnceAsync(int statusCode, string reason, string body)
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
            using NetworkStream stream = client.GetStream();
            var buf = new byte[4096];
            int n = await stream.ReadAsync(buf, TestContext.Current.CancellationToken);
            string req = Encoding.ASCII.GetString(buf, 0, n);
            string resp = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), TestContext.Current.CancellationToken);
            await stream.FlushAsync(TestContext.Current.CancellationToken);
            return req;
        }

        Task<string> acceptPrg = AcceptOnceAsync(200, "OK", "");
        await Ultimate64Client.PlaySidOrPrgAsync($"127.0.0.1:{port}", prgPath, TestContext.Current.CancellationToken);
        string prgReq = await acceptPrg;
        Assert.StartsWith("POST /v1/runners:run_prg ", prgReq, StringComparison.Ordinal);

        Task<string> acceptSid = AcceptOnceAsync(500, "Internal Server Error", "bad sid");
        var httpEx = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Ultimate64Client.PlaySidOrPrgAsync($"http://127.0.0.1:{port}/", sidPath, TestContext.Current.CancellationToken));
        string sidReq = await acceptSid;
        Assert.StartsWith("POST /v1/runners:sidplay ", sidReq, StringComparison.Ordinal);
        Assert.Contains("500", httpEx.Message, StringComparison.Ordinal);
    }
}
