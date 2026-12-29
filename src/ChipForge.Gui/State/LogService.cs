using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChipForge.Gui.State;

public enum LogLevel { Info, Success, Warning, Error }

public sealed record LogLine(DateTime Time, string Text, LogLevel Level)
{
    public string TimeText => Time.ToString("HH:mm:ss");
    public bool IsWarning => Level == LogLevel.Warning;
    public bool IsError => Level == LogLevel.Error;
    public bool IsSuccess => Level == LogLevel.Success;
}

/// <summary>
/// Central diagnostic log. Retains a bounded rolling history of lines, exposes a filtered view
/// for the console drawer and warning/error counters for the status-bar badges. Thread-safe via <see cref="Post"/>.
/// </summary>
public sealed partial class LogService : ObservableObject
{
    internal const int MaxHistoryEntries = 3000;
    internal const int TrimRetainEntries = 2500;

    private readonly List<LogLine> _all = [];
    private readonly BatchObservableCollection<LogLine> _visible = [];

    [ObservableProperty] private bool _warnOnly;
    [ObservableProperty] private int _warningCount;
    [ObservableProperty] private int _errorCount;
    [ObservableProperty] private LogLine? _lastLine;

    public ObservableCollection<LogLine> Visible => _visible;

    /// <summary>Raised on the UI thread for every error line (shell may auto-open the console).</summary>
    public event Action<LogLine>? ErrorLogged;

    public bool IsEmpty => _all.Count == 0;

    public void Post(string line) => Dispatcher.UIThread.Post(() => Append(line));

    public void Append(string text)
    {
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.Length == 0 && text.Length > 0 && text.StartsWith('\n'))
                continue;
            var entry = new LogLine(DateTime.Now, raw, Classify(raw));
            _all.Add(entry);
            if (entry.Level == LogLevel.Warning) WarningCount++;
            if (entry.Level == LogLevel.Error) ErrorCount++;
            if (!WarnOnly || IsWarnOrError(entry))
                _visible.Add(entry);
            if (raw.Length > 0)
                LastLine = entry;
            if (entry.Level == LogLevel.Error)
                ErrorLogged?.Invoke(entry);
            if (_all.Count >= MaxHistoryEntries + (MaxHistoryEntries - TrimRetainEntries))
                TrimOldestEntries();
        }
        if (_all.Count > MaxHistoryEntries)
            TrimOldestEntries();
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Clear()
    {
        _all.Clear();
        _visible.Clear();
        WarningCount = 0;
        ErrorCount = 0;
        LastLine = null;
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnWarnOnlyChanged(bool value)
    {
        _visible.ReplaceAll(value ? _all.Where(IsWarnOrError) : _all);
    }

    private void TrimOldestEntries()
    {
        int removeCount = _all.Count - TrimRetainEntries;
        if (removeCount <= 0)
            return;

        int removedWarnings = 0;
        int removedErrors = 0;
        int removedVisible = 0;
        bool warnOnly = WarnOnly;

        for (int i = 0; i < removeCount; i++)
        {
            var removed = _all[i];
            if (removed.Level == LogLevel.Warning) removedWarnings++;
            else if (removed.Level == LogLevel.Error) removedErrors++;
            if (!warnOnly || IsWarnOrError(removed)) removedVisible++;
        }

        _all.RemoveRange(0, removeCount);
        if (removedWarnings > 0) WarningCount = Math.Max(0, WarningCount - removedWarnings);
        if (removedErrors > 0) ErrorCount = Math.Max(0, ErrorCount - removedErrors);
        if (removedVisible > 0) _visible.RemoveRangeFromStart(removedVisible);
    }

    public string ExportText(bool visibleOnly = true)
    {
        var sb = new StringBuilder();
        foreach (var l in visibleOnly ? Visible.ToList() : _all)
            sb.AppendLine(l.Text);
        return sb.ToString();
    }

    private static bool IsWarnOrError(LogLine l) =>
        l.Level is LogLevel.Warning or LogLevel.Error || l.Text.Contains("Fidelity:", StringComparison.OrdinalIgnoreCase);

    private static LogLevel Classify(string line)
    {
        if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || line.Contains("ERR:", StringComparison.OrdinalIgnoreCase))
            return LogLevel.Error;
        if (line.Contains("WARN", StringComparison.OrdinalIgnoreCase))
            return LogLevel.Warning;
        if (line.TrimStart().StartsWith("->", StringComparison.Ordinal) || line.Contains("complete", StringComparison.OrdinalIgnoreCase))
            return LogLevel.Success;
        return LogLevel.Info;
    }

    private sealed class BatchObservableCollection<T> : ObservableCollection<T>
    {
        public void RemoveRangeFromStart(int count)
        {
            if (count <= 0) return;
            CheckReentrancy();
            if (Items is List<T> list)
            {
                list.RemoveRange(0, Math.Min(count, list.Count));
            }
            else
            {
                int actual = Math.Min(count, Items.Count);
                for (int i = 0; i < actual; i++)
                    Items.RemoveAt(0);
            }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        public void ReplaceAll(IEnumerable<T> items)
        {
            CheckReentrancy();
            Items.Clear();
            if (Items is List<T> list)
            {
                list.AddRange(items);
            }
            else
            {
                foreach (var item in items)
                    Items.Add(item);
            }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
