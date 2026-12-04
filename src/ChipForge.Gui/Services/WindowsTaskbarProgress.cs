using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;

namespace ChipForge.Gui.Services;

/// <summary>
/// Lightweight zero-dependency Windows 7/10/11 Taskbar progress indicator using <c>ITaskbarList3</c>.
/// Safe no-op on non-Windows platforms and in headless test environments.
/// </summary>
public static class WindowsTaskbarProgress
{
    public enum State
    {
        NoProgress = 0,
        Indeterminate = 1,
        Normal = 2,
        Error = 4,
        Paused = 8,
    }

    private static readonly object InitLock = new();
    private static ITaskbarList3? _instance;
    private static bool _initFailed;

    public static void SetProgress(Window? window, State state, double percent)
    {
        if (!OperatingSystem.IsWindows() || window is null)
            return;

        IntPtr hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        var taskbar = GetTaskbar();
        if (taskbar is null)
            return;

        try
        {
            taskbar.SetProgressState(hwnd, (int)state);
            if (state is State.Normal or State.Paused or State.Error)
            {
                ulong cur = (ulong)Math.Clamp(Math.Round(percent * 10.0), 0, 1000);
                taskbar.SetProgressValue(hwnd, cur, 1000UL);
            }
        }
        catch
        {
            // Ignore transient shell/COM errors (e.g., explorer restart or closing window)
        }
    }

    [SupportedOSPlatform("windows")]
    private static ITaskbarList3? GetTaskbar()
    {
        if (_initFailed) return null;
        if (_instance is not null) return _instance;

        lock (InitLock)
        {
            if (_initFailed) return null;
            if (_instance is not null) return _instance;
            try
            {
                var type = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"));
                if (type is null || Activator.CreateInstance(type) is not ITaskbarList3 tb)
                {
                    _initFailed = true;
                    return null;
                }
                tb.HrInit();
                _instance = tb;
                return _instance;
            }
            catch
            {
                _initFailed = true;
                return null;
            }
        }
    }

    [ComImport]
    [Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        // ITaskbarList
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);

        // ITaskbarList2
        [PreserveSig] int MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);

        // ITaskbarList3
        [PreserveSig] int SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
        [PreserveSig] int SetProgressState(IntPtr hwnd, int tbpFlags);
    }
}
