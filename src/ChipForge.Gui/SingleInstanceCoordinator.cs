using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ChipForge.Core.Audio2Sid;

namespace ChipForge.Gui;

/// <summary>
/// Per-user single-instance coordinator using a local Mutex and Named Pipe.
/// Starts listening immediately on acquisition and buffers incoming launch requests until the
/// UI attaches its handler, preventing cold-start races during splash/SidFont initialization.
/// </summary>
internal sealed class SingleInstanceCoordinator : IDisposable
{
    public const string NewWindowFlag = "--new-window";

    private static readonly string DefaultPipeName = BuildPerUserPipeName();

    private readonly string _pipeName;
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<string?> _pendingRequests = new();
    private readonly object _handlerLock = new();
    private Action<string?>? _handler;
    private Task? _serverTask;
    private int _disposed;

    private SingleInstanceCoordinator(Mutex mutex, string pipeName)
    {
        _mutex = mutex;
        _pipeName = pipeName;
    }

    public static bool HasNewWindowFlag(string[]? args) =>
        args is { Length: > 0 } && args.Any(a => string.Equals(a?.Trim(), NewWindowFlag, StringComparison.OrdinalIgnoreCase));

    public static bool IsSupportedStartupFile(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Equals(".sng", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mid", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".sidfont", StringComparison.OrdinalIgnoreCase))
            return true;
        return Audio2SidService.IsSupportedAudioFile(path);
    }

    public static bool ReplacesActiveProjectOnOpen(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".sng", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mid", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase)
            || Audio2SidService.IsSupportedAudioFile(path);
    }

    public static string? ExtractStartupFilePath(string[]? args)
    {
        if (args is null)
            return null;
        foreach (string raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string trimmed = raw.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed))
                continue;
            if (string.Equals(trimmed, NewWindowFlag, StringComparison.OrdinalIgnoreCase))
                continue;
            if (trimmed.StartsWith("-", StringComparison.Ordinal))
                continue;
            if (File.Exists(trimmed) && IsSupportedStartupFile(trimmed))
                return Path.GetFullPath(trimmed);
        }
        return null;
    }

    public static bool LaunchNewWindow(string filePath)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return false;

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
            };

            string exeName = Path.GetFileNameWithoutExtension(exe);
            if (string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string[] cmdArgs = Environment.GetCommandLineArgs();
                if (cmdArgs.Length == 0 || string.IsNullOrWhiteSpace(cmdArgs[0]) || !File.Exists(cmdArgs[0]))
                    return false;
                psi.ArgumentList.Add(Path.GetFullPath(cmdArgs[0]));
            }

            psi.ArgumentList.Add(NewWindowFlag);
            psi.ArgumentList.Add(Path.GetFullPath(filePath));
            using var proc = Process.Start(psi);
            return proc is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns <c>false</c> when another running instance accepted the forwarded launch request
    /// and this process should exit cleanly. Returns <c>true</c> to proceed with launching this window.
    /// </summary>
    public static bool TryForwardOrAcquire(string[] args, out SingleInstanceCoordinator? coordinator) =>
        TryForwardOrAcquire(args, DefaultPipeName, out coordinator);

    internal static bool TryForwardOrAcquire(string[] args, string pipeName, out SingleInstanceCoordinator? coordinator)
    {
        coordinator = null;
        if (HasNewWindowFlag(args))
            return true;

        string mutexName = $@"Local\{pipeName}";
        bool createdNew;
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: true, mutexName, out createdNew);
        }
        catch
        {
            mutex?.Dispose();
            return true;
        }

        if (createdNew)
        {
            coordinator = new SingleInstanceCoordinator(mutex, pipeName);
            coordinator.EnsureServerStarted();
            return true;
        }

        mutex.Dispose();
        string? filePath = ExtractStartupFilePath(args);
        if (TrySendToPrimary(pipeName, filePath ?? string.Empty))
            return false;

        // Primary instance may be exiting or unresponsive; proceed as standalone launch.
        return true;
    }

    public void AttachHandler(Action<string?> onFileReceived)
    {
        ArgumentNullException.ThrowIfNull(onFileReceived);
        EnsureServerStarted();

        lock (_handlerLock)
        {
            _handler = onFileReceived;
        }

        while (_pendingRequests.TryDequeue(out string? pending))
            onFileReceived(pending);
    }

    private void EnsureServerStarted()
    {
        lock (_handlerLock)
        {
            if (_serverTask is not null || Volatile.Read(ref _disposed) != 0)
                return;
            CancellationToken ct = _cts.Token;
            _serverTask = Task.Run(() => RunServerLoopAsync(ct));
        }
    }

    private void DispatchOrQueue(string? path)
    {
        Action<string?>? handler;
        lock (_handlerLock)
        {
            handler = _handler;
            if (handler is null)
            {
                _pendingRequests.Enqueue(path);
                return;
            }
        }
        handler(path);
    }

    private async Task RunServerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                string? line = await reader.ReadLineAsync(readTimeoutCts.Token).ConfigureAwait(false);
                string? path = string.IsNullOrWhiteSpace(line) ? null : line.Trim();
                DispatchOrQueue(path);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Client connected but stalled before sending newline; recycle pipe server.
            }
            catch (IOException)
            {
                // Client disconnected before writing payload; continue accepting next launch.
            }
            catch
            {
                if (ct.IsCancellationRequested)
                    break;
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private static bool TrySendToPrimary(string pipeName, string payload)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeout: 1500);
            byte[] bytes = Encoding.UTF8.GetBytes(payload + "\n");
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildPerUserPipeName()
    {
        // Deterministic SHA-256 across processes (.NET GetHashCode is randomized per process).
        string identity = $"{Environment.UserDomainName}\\{Environment.UserName}".ToUpperInvariant();
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"ChipForgeStudio.SingleInstance.{Convert.ToHexString(digest, 0, 8)}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Task? serverTask;
        lock (_handlerLock)
        {
            _cts.Cancel();
            serverTask = _serverTask;
        }

        if (serverTask is { IsCompleted: false })
        {
            _ = serverTask.ContinueWith(
                static (t, state) =>
                {
                    _ = t.Exception;
                    ((CancellationTokenSource)state!).Dispose();
                },
                _cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else
        {
            _cts.Dispose();
        }

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Mutex not owned on calling thread.
        }

        _mutex.Dispose();
    }
}
