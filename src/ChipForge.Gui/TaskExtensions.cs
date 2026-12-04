using System;
using System.Threading.Tasks;

namespace ChipForge.Gui;

internal static class TaskExtensions
{
    public static void FireAndForget(this Task task, Action<string>? log = null, string? context = null)
    {
        task.ContinueWith(t =>
        {
            if (t.Exception is not { } agg) return;
            var ex = agg.Flatten().InnerException ?? agg;
            string msg = string.IsNullOrWhiteSpace(context)
                ? $"[Async] {ex.Message}"
                : $"[{context}] {ex.Message}";
            if (log is not null) log(msg);
            else System.Diagnostics.Debug.WriteLine(msg);
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }
}
