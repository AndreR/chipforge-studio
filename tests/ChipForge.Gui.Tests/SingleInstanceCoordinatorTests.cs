using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace ChipForge.Gui.Tests;

public sealed class SingleInstanceCoordinatorTests
{
    [Fact]
    public void HasNewWindowFlag_DetectsCaseInsensitiveFlag()
    {
        Assert.False(SingleInstanceCoordinator.HasNewWindowFlag(null));
        Assert.False(SingleInstanceCoordinator.HasNewWindowFlag([]));
        Assert.False(SingleInstanceCoordinator.HasNewWindowFlag(["song.sng"]));
        Assert.True(SingleInstanceCoordinator.HasNewWindowFlag(["--new-window"]));
        Assert.True(SingleInstanceCoordinator.HasNewWindowFlag(["song.sng", "  --NEW-WINDOW  "]));
    }

    [Fact]
    public void ExtractStartupFilePath_FiltersFlagsQuotesDirectoriesAndUnsupportedExtensions()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cf_si_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string sng = Path.Combine(dir, "My Song äöü.sng");
            string txt = Path.Combine(dir, "notes.txt");
            File.WriteAllText(sng, "dummy");
            File.WriteAllText(txt, "dummy");

            Assert.Null(SingleInstanceCoordinator.ExtractStartupFilePath([dir]));
            Assert.Null(SingleInstanceCoordinator.ExtractStartupFilePath([txt]));
            Assert.Null(SingleInstanceCoordinator.ExtractStartupFilePath([Path.Combine(dir, "missing.sng")]));
            Assert.Equal(
                Path.GetFullPath(sng),
                SingleInstanceCoordinator.ExtractStartupFilePath(["--new-window", "--unknown", $"\"{sng}\""]));
            Assert.False(SingleInstanceCoordinator.ReplacesActiveProjectOnOpen(Path.Combine(dir, "pack.sidfont")));
            Assert.True(SingleInstanceCoordinator.ReplacesActiveProjectOnOpen(sng));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TryForwardOrAcquire_BuffersColdStartForwardsAndSupportsSequentialClientsAndForeignDispose()
    {
        string pipeName = $"ChipForgeStudio.Test.{Guid.NewGuid():N}";
        string dir = Path.Combine(Path.GetTempPath(), $"cf_si_ipc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string file1 = Path.Combine(dir, "first song äöü.sng");
            string file2 = Path.Combine(dir, "second song.mid");
            File.WriteAllText(file1, "1");
            File.WriteAllText(file2, "2");

            // Primary acquires mutex and starts pipe server immediately (no UI handler attached yet).
            Assert.True(SingleInstanceCoordinator.TryForwardOrAcquire([], pipeName, out var primary));
            Assert.NotNull(primary);

            // Cold-start forwards arriving before AttachHandler must be buffered, not dropped.
            Assert.False(SingleInstanceCoordinator.TryForwardOrAcquire([file1], pipeName, out var sec1));
            Assert.Null(sec1);
            Assert.False(SingleInstanceCoordinator.TryForwardOrAcquire([], pipeName, out var secFocus));
            Assert.Null(secFocus);

            // --new-window must bypass IPC and succeed as standalone.
            Assert.True(SingleInstanceCoordinator.TryForwardOrAcquire(["--new-window", file2], pipeName, out var standalone));
            Assert.Null(standalone);

            var received = new ConcurrentQueue<string?>();
            var tcsAll = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            primary!.AttachHandler(p =>
            {
                received.Enqueue(p);
                if (received.Count >= 3)
                    tcsAll.TrySetResult(true);
            });

            // Live forward after AttachHandler.
            Assert.False(SingleInstanceCoordinator.TryForwardOrAcquire([file2], pipeName, out var sec2));
            Assert.Null(sec2);

            await tcsAll.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            string?[] items = received.ToArray();
            Assert.Equal(3, items.Length);
            Assert.Equal(Path.GetFullPath(file1), items[0]);
            Assert.Null(items[1]);
            Assert.Equal(Path.GetFullPath(file2), items[2]);

            // Dispose on a foreign thread must not throw ApplicationException.
            await Task.Run(() => primary.Dispose(), TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Locales_ContainAllOpenExternalKeysWithFormatPlaceholder()
    {
        string localesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "ChipForge.Gui", "Locales"));
        string[] langs = ["de", "en", "es", "fi", "fr", "hu", "it", "nl", "pl", "sv"];
        string[] keys = ["OpenExternalTitle", "OpenExternalPromptNamed", "OpenExternalHere", "OpenExternalNewWindow", "CancelBtn"];

        foreach (string lang in langs)
        {
            string path = Path.Combine(localesDir, $"{lang}.json");
            Assert.True(File.Exists(path), $"Missing locale file: {path}");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (string key in keys)
            {
                Assert.True(doc.RootElement.TryGetProperty(key, out var val), $"Missing '{key}' in {lang}.json");
                Assert.False(string.IsNullOrWhiteSpace(val.GetString()), $"Empty '{key}' in {lang}.json");
            }
            Assert.Contains("{0}", doc.RootElement.GetProperty("OpenExternalPromptNamed").GetString());
        }
    }
}
