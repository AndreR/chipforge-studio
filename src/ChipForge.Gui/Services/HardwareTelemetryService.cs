using System;
using System.Runtime.InteropServices;

namespace ChipForge.Gui.Services;

public readonly record struct HardwareTelemetrySample(
    double CpuPercent,
    bool HasGpu,
    string GpuName,
    double GpuPercent,
    int GpuTempC,
    double GpuPowerWatts,
    int VramUsedMb,
    int VramTotalMb);

/// <summary>
/// Zero-overhead Windows hardware telemetry:
/// - CPU % via Win32 GetSystemTimes (kernel32.dll, no WMI / PerformanceCounter overhead).
/// - NVIDIA GPU %, Temperature (°C), Power (W) and VRAM via nvml.dll P/Invoke (no admin rights, no nvidia-smi child processes).
/// Falls back silently to CPU-only if nvml.dll is absent or fails to initialize.
/// </summary>
public sealed class HardwareTelemetryService : IDisposable
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;

    private bool _nvmlInitialized;
    private IntPtr _nvmlDevice;
    private string _gpuName = "";
    private bool _disposed;

    public HardwareTelemetryService()
    {
        TryInitCpuBaseline();
        TryInitNvml();
    }

    public bool HasGpu => _nvmlInitialized && _nvmlDevice != IntPtr.Zero;
    public string GpuName => _gpuName;

    public HardwareTelemetrySample Sample()
    {
        double cpu = SampleCpuPercent();
        if (!HasGpu)
            return new HardwareTelemetrySample(cpu, false, "", 0, 0, 0, 0, 0);

        double gpuPct = 0;
        int tempC = 0;
        double powerW = 0;
        int vramUsed = 0;
        int vramTotal = 0;

        try
        {
            if (nvmlDeviceGetUtilizationRates(_nvmlDevice, out var util) == 0)
                gpuPct = Math.Clamp(util.Gpu, 0u, 100u);
            if (nvmlDeviceGetTemperature(_nvmlDevice, 0 /* NVML_TEMPERATURE_GPU */, out uint t) == 0)
                tempC = (int)t;
            if (nvmlDeviceGetPowerUsage(_nvmlDevice, out uint mw) == 0)
                powerW = mw / 1000.0;
            if (nvmlDeviceGetMemoryInfo(_nvmlDevice, out var mem) == 0)
            {
                vramUsed = (int)(mem.Used / (1024UL * 1024UL));
                vramTotal = (int)(mem.Total / (1024UL * 1024UL));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Expected when NVML driver is unavailable
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Telemetry] NVML sample error: {ex.Message}");
        }

        return new HardwareTelemetrySample(cpu, true, _gpuName, gpuPct, tempC, powerW, vramUsed, vramTotal);
    }

    private void TryInitCpuBaseline()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasCpuBaseline = true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Telemetry] CPU baseline init failed: {ex.Message}");
        }
    }

    private double SampleCpuPercent()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        try
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
                return 0;
            if (!_hasCpuBaseline)
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasCpuBaseline = true;
                return 0;
            }

            ulong dIdle = idle - _prevIdle;
            ulong dKernel = kernel - _prevKernel;
            ulong dUser = user - _prevUser;
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            ulong total = dKernel + dUser;
            if (total == 0) return 0;
            double busy = (double)(total > dIdle ? total - dIdle : 0UL) / total * 100.0;
            return Math.Clamp(busy, 0.0, 100.0);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Telemetry] CPU sample error: {ex.Message}");
            return 0;
        }
    }

    private void TryInitNvml()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (nvmlInit_v2() != 0)
                return;
            _nvmlInitialized = true;
            if (nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDevice) != 0 || _nvmlDevice == IntPtr.Zero)
            {
                nvmlShutdown();
                _nvmlInitialized = false;
                return;
            }

            byte[] nameBuf = new byte[96];
            if (nvmlDeviceGetName(_nvmlDevice, nameBuf, (uint)nameBuf.Length) == 0)
            {
                int zero = Array.IndexOf(nameBuf, (byte)0);
                _gpuName = System.Text.Encoding.ASCII.GetString(nameBuf, 0, zero >= 0 ? zero : nameBuf.Length).Trim();
            }
            if (string.IsNullOrWhiteSpace(_gpuName))
                _gpuName = "NVIDIA GPU";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nvmlInitialized = false;
            _nvmlDevice = IntPtr.Zero;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Telemetry] NVML init error: {ex.Message}");
            _nvmlInitialized = false;
            _nvmlDevice = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_nvmlInitialized)
        {
            try { nvmlShutdown(); } catch { }
            _nvmlInitialized = false;
            _nvmlDevice = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliWatts);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);
}
