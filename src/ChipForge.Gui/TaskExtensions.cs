using System;
using System.Diagnostics;
using System.Threading.Tasks;
using ChipForge.Gui.ViewModels;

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
            else Debug.WriteLine(msg);
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    public static async Task RunSafeAsync(
        Func<Task> action,
        string context,
        Action<string>? log = null,
        Action<string>? onError = null)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            string msg = $"[{context}] ERROR: {ex.Message}";
            if (log is not null) log(msg);
            else Debug.WriteLine(msg);
            onError?.Invoke(ex.Message);
        }
    }

    public static Task RunSafeAsync(
        Func<Task> action,
        string context,
        MainViewModel? vm,
        bool showToast = false)
    {
        return RunSafeAsync(
            action,
            context,
            log: vm is not null ? vm.Log.Append : null,
            onError: vm is not null && showToast
                ? err => vm.ShowToast(Loc.Format("ToastError", err), 4000)
                : null);
    }

    public static void RunSafe(
        this MainViewModel? vm,
        Func<MainViewModel, Task> action,
        string context,
        bool showToast = false)
    {
        if (vm is null) return;
        _ = RunSafeAsync(() => action(vm), context, vm, showToast);
    }

    public static void RunUiSafe(
        Func<Task> action,
        string context,
        MainViewModel? vm = null,
        bool showToast = false)
    {
        _ = RunSafeAsync(action, context, vm, showToast);
    }

    public static void RunUiSafe(
        Func<Task> action,
        string context,
        Action<string>? log,
        Action<string>? onError = null)
    {
        _ = RunSafeAsync(action, context, log, onError);
    }
}
