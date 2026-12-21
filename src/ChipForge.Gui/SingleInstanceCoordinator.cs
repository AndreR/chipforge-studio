using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ChipForge.Gui;

/// <summary>
/// Per-user single-instance coordinator using a local Mutex and Named Pipe.
/// Secondary launches forward their startup file path (or focus signal) to the running
/// instance unless <c>--new-window</c> is explicitly passed.
/// </summary>
internal sealed class SingleInstanceCoordinator : IDisposable
{
    public const string NewWindowFlag = "--new-window";

    private static readonly string PipeName = BuildPerUserPipeName();
    private static readonly string MutexName = $@"Local\{PipeName}";

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();
    private Task? _serverTask;
    private bool _disposed;

    private SingleInstanceCoordinator(Mutex mutex)
    {
        _mutex = mutex;
    }

    public static bool HasNewWindowFlag(string[]? args) =>
        args is { Length: > 0 } && args.Any(a => string.Equals(a?.Trim(), NewWindowFlag, StringComparison.OrdinalIgnoreCase));

    public static bool LaunchNewWindow(string filePath)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return false;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(NewWindowFlag);
            psi.ArgumentList.Add(Path.GetFullPath(filePath));
            System.Diagnostics.Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string? ExtractStartupFilePath(string[]? args)
    {
        if (args is null)
            return null;
        foreach (string raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string trimmed = raw.Trim();
            if (string.Equals(trimmed, NewWindowFlag, StringComparison.OrdinalIgnoreCase))
                continue;
            if (trimmed.StartsWith("-", StringComparison.Ordinal))
                continue;
            if (File.Exists(trimmed))
                return Path.GetFullPath(trimmed);
        }
        return null;
    }

    /// <summary>
    /// Returns <c>false</c> when another running instance accepted the forwarded launch request
    /// and this process should exit cleanly. Returns <c>true</c> to proceed with launching this window.
    /// </summary>
    public static bool TryForwardOrAcquire(string[] args, out SingleInstanceCoordinator? coordinator)
    {
        coordinator = null;
        if (HasNewWindowFlag(args))
            return true;

        bool createdNew;
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: true, MutexName, out createdNew);
        }
        catch
        {
            mutex?.Dispose();
            return true;
        }

        if (createdNew)
        {
            coordinator = new SingleInstanceCoordinator(mutex);
            return true;
        }

        mutex.Dispose();
        string? filePath = ExtractStartupFilePath(args);
        if (TrySendToPrimary(filePath ?? string.Empty))
            return false;

        // Primary instance may be exiting or unresponsive; proceed as standalone launch.
        return true;
    }

    public void StartListening(Action<string?> onFileReceived)
    {
        ArgumentNullException.ThrowIfNull(onFileReceived);
        if (_serverTask is not null || _disposed)
            return;

        _serverTask = Task.Run(() => RunServerLoopAsync(onFileReceived, _cts.Token));
    }

    private async Task RunServerLoopAsync(Action<string?> onFileReceived, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                string? path = string.IsNullOrWhiteSpace(line) ? null : line.Trim();
                onFileReceived(path);
            }
            catch (OperationCanceledException)
            {
                break;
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

    private static bool TrySendToPrimary(string payload)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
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

    private static string BuildPerUserPipeName()
    {
        // Must use a deterministic hash across processes (.NET GetHashCode is randomized per process).
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName.ToUpperInvariant()));
        return $"ChipForgeStudio.SingleInstance.{Convert.ToHexString(digest, 0, 4)}";
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cts.Cancel();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Mutex not owned on calling thread.
        }
        _mutex.Dispose();
        _cts.Dispose();
    }
}
