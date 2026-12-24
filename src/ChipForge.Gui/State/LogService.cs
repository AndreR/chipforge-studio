using System;
using System.Collections.ObjectModel;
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
/// Central diagnostic log. Keeps all lines, exposes a filtered view for the console drawer and
/// warning/error counters for the status-bar badges. Thread-safe via <see cref="Post"/>.
/// </summary>
public sealed partial class LogService : ObservableObject
{
    private readonly System.Collections.Generic.List<LogLine> _all = [];

    [ObservableProperty] private bool _warnOnly;
    [ObservableProperty] private int _warningCount;
    [ObservableProperty] private int _errorCount;
    [ObservableProperty] private LogLine? _lastLine;

    public ObservableCollection<LogLine> Visible { get; } = [];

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
                Visible.Add(entry);
            if (raw.Length > 0)
                LastLine = entry;
            if (entry.Level == LogLevel.Error)
                ErrorLogged?.Invoke(entry);
        }
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Clear()
    {
        _all.Clear();
        Visible.Clear();
        WarningCount = 0;
        ErrorCount = 0;
        LastLine = null;
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnWarnOnlyChanged(bool value)
    {
        Visible.Clear();
        foreach (var l in _all.Where(l => !value || IsWarnOrError(l)))
            Visible.Add(l);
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
}
