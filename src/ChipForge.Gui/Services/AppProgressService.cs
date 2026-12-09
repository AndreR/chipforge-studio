using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChipForge.Gui.Services;

public enum ActivityPriority
{
    Background = 0,
    Normal = 1,
    Foreground = 2,
}

/// <summary>
/// Centralized application-wide activity and progress coordinator.
/// Any long-running operation acquires an <see cref="ActivityHandle"/> via <see cref="Begin"/>;
/// the highest-priority active job automatically drives <see cref="Shell.StatusBar"/>, the scope
/// spectrum busy animation, and the Windows taskbar progress indicator.
/// </summary>
public sealed partial class AppProgressService : ObservableObject
{
    private readonly Lock _lock = new();
    private readonly List<ActivityHandle> _active = [];
    private long _nextSeq;
    private long _publishSeq;

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _hasStatusText;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private bool _hasScopeActivity;
    [ObservableProperty] private bool _hasTaskbarProgress;
    [ObservableProperty] private double _taskbarProgress;

    public ActivityHandle Begin(
        string status = "",
        bool isIndeterminate = true,
        bool animateScope = false,
        bool showInTaskbar = false,
        ActivityPriority priority = ActivityPriority.Foreground,
        Action? onCancel = null)
    {
        ActivityHandle handle;
        lock (_lock)
        {
            handle = new ActivityHandle(
                this,
                ++_nextSeq,
                status ?? "",
                isIndeterminate,
                animateScope,
                showInTaskbar,
                priority,
                onCancel);
            _active.Add(handle);
        }
        Publish();
        return handle;
    }

    public void CancelActive()
    {
        Action? cancel = null;
        lock (_lock)
        {
            var top = SelectTopLocked();
            if (top?.OnCancel is { } direct)
            {
                cancel = direct;
            }
            else
            {
                for (int i = _active.Count - 1; i >= 0; i--)
                {
                    if (_active[i].OnCancel is { } c)
                    {
                        cancel = c;
                        break;
                    }
                }
            }
        }
        cancel?.Invoke();
    }

    internal void Update(ActivityHandle handle, string? status, double? progress, bool? isIndeterminate)
    {
        lock (_lock)
        {
            if (!_active.Contains(handle)) return;
            if (status is not null) handle.Status = status;
            if (progress is { } p) handle.Percent = Math.Clamp(p, 0.0, 100.0);
            if (isIndeterminate is { } ind) handle.Indeterminate = ind;
        }
        Publish();
    }

    internal void Complete(ActivityHandle handle)
    {
        bool removed;
        lock (_lock)
        {
            removed = _active.Remove(handle);
        }
        if (removed)
            Publish();
    }

    private ActivityHandle? SelectTopLocked()
    {
        ActivityHandle? best = null;
        foreach (var h in _active)
        {
            if (best is null
                || h.Priority > best.Priority
                || (h.Priority == best.Priority && h.Seq > best.Seq))
            {
                best = h;
            }
        }
        return best;
    }

    private void Publish()
    {
        long seq;
        bool active;
        bool indet;
        double pct;
        string text;
        bool canCancel;
        bool scopeBusy;
        bool hasTaskbar;
        double taskbarPct;

        lock (_lock)
        {
            seq = ++_publishSeq;
            var top = SelectTopLocked();
            active = top is not null;
            if (top is not null)
            {
                indet = top.Indeterminate;
                pct = top.Percent;
                text = top.Status;
                canCancel = top.OnCancel is not null;
                scopeBusy = _active.Exists(a => a.AnimateScope);

                ActivityHandle? taskbarJob = null;
                foreach (var h in _active)
                {
                    if (!h.ShowInTaskbar || h.Indeterminate) continue;
                    if (taskbarJob is null || h.Priority > taskbarJob.Priority || (h.Priority == taskbarJob.Priority && h.Seq > taskbarJob.Seq))
                        taskbarJob = h;
                }
                hasTaskbar = taskbarJob is not null;
                taskbarPct = taskbarJob?.Percent ?? 0.0;
            }
            else
            {
                indet = false;
                pct = 0.0;
                text = "";
                canCancel = false;
                scopeBusy = false;
                hasTaskbar = false;
                taskbarPct = 0.0;
            }
        }

        void Apply()
        {
            lock (_lock)
            {
                if (seq != _publishSeq) return;
            }
            IsActive = active;
            IsIndeterminate = indet;
            Progress = pct;
            StatusText = text;
            HasStatusText = !string.IsNullOrWhiteSpace(text);
            CanCancel = canCancel;
            HasScopeActivity = scopeBusy;
            HasTaskbarProgress = hasTaskbar;
            TaskbarProgress = taskbarPct;
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    public sealed class ActivityHandle : IDisposable
    {
        private readonly AppProgressService _owner;
        private int _disposed;

        internal ActivityHandle(
            AppProgressService owner,
            long seq,
            string status,
            bool indeterminate,
            bool animateScope,
            bool showInTaskbar,
            ActivityPriority priority,
            Action? onCancel)
        {
            _owner = owner;
            Seq = seq;
            Status = status;
            Indeterminate = indeterminate;
            AnimateScope = animateScope;
            ShowInTaskbar = showInTaskbar;
            Priority = priority;
            OnCancel = onCancel;
        }

        internal long Seq { get; }
        internal string Status { get; set; }
        internal double Percent { get; set; }
        internal bool Indeterminate { get; set; }
        internal bool AnimateScope { get; }
        internal bool ShowInTaskbar { get; }
        internal ActivityPriority Priority { get; }
        internal Action? OnCancel { get; }

        public void Report(string? status = null, double? percent = null, bool? isIndeterminate = null)
            => _owner.Update(this, status, percent, isIndeterminate);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _owner.Complete(this);
        }
    }
}
