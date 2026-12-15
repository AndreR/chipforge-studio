using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace ChipForge.Gui.Services;

/// <summary>
/// Lightweight, dependency-free Windows Multimedia (winmm.dll) MIDI-In listener for
/// live USB-MIDI keyboard step- and real-time recording into the Tracker and Synth.
/// Coordinates a single shared device handle across workspaces with hot-plug refresh.
/// </summary>
public sealed class MidiInputService : IDisposable
{
    private const uint MimData = 0x3C3;
    private const uint CallbackFunction = 0x00030000;

    private delegate void MidiInProc(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, uint dwParam1, uint dwParam2);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MidiInCapsW
    {
        public ushort Mid;
        public ushort Pid;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Pname;
        public uint Support;
    }

    [DllImport("winmm.dll")]
    private static extern uint midiInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint midiInGetDevCapsW(UIntPtr uDeviceID, out MidiInCapsW lpMidiInCaps, uint cbMidiInCaps);

    [DllImport("winmm.dll")]
    private static extern uint midiInOpen(out IntPtr lphMidiIn, uint uDeviceID, MidiInProc dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint midiInStart(IntPtr hMidiIn);

    [DllImport("winmm.dll")]
    private static extern uint midiInStop(IntPtr hMidiIn);

    [DllImport("winmm.dll")]
    private static extern uint midiInReset(IntPtr hMidiIn);

    [DllImport("winmm.dll")]
    private static extern uint midiInClose(IntPtr hMidiIn);

    private readonly MidiInProc _callback; // pinned delegate instance for winmm
    private readonly Func<List<string>> _deviceEnumerator;
    private readonly Func<string> _offLabelProvider;
    private readonly Func<int, bool>? _openDeviceOverride;
    private readonly Action? _closeDeviceOverride;
    private IntPtr _handle;
    private int _disposed;
    private int _selectedDeviceIndex;
    private string? _selectedDeviceName;
    private bool _suppressSelectionApply;

    public MidiInputService()
        : this(ListDeviceNames, () => Loc.Instance["MidiInOff"])
    {
    }

    internal MidiInputService(
        Func<List<string>> deviceEnumerator,
        Func<string>? offLabelProvider = null,
        Func<int, bool>? openDeviceOverride = null,
        Action? closeDeviceOverride = null)
    {
        _callback = OnMidiInMessage;
        _deviceEnumerator = deviceEnumerator ?? ListDeviceNames;
        _offLabelProvider = offLabelProvider ?? (() => Loc.Instance["MidiInOff"]);
        _openDeviceOverride = openDeviceOverride;
        _closeDeviceOverride = closeDeviceOverride;
        RefreshDevices();
    }

    public event Action<int, int>? NoteOn;
    public event Action<int>? NoteOff;
    public event Action<int>? SelectedDeviceIndexChanged;
    public event Action? DevicesRefreshed;

    public ObservableCollection<string> DeviceNames { get; } = [];

    public int SelectedDeviceIndex
    {
        get => _selectedDeviceIndex;
        set
        {
            if (_suppressSelectionApply || value < 0)
                return;
            int clamped = Math.Clamp(value, 0, Math.Max(0, DeviceNames.Count - 1));
            if (clamped == _selectedDeviceIndex)
                return;
            ApplyDeviceSelection(clamped);
        }
    }

    public bool IsOpen => Interlocked.CompareExchange(ref _handle, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero;

    public void RefreshDevices()
    {
        string? prevName = _selectedDeviceIndex > 0 ? _selectedDeviceName : null;
        int prevIndex = _selectedDeviceIndex;
        var rawDevices = _deviceEnumerator();

        var desired = new List<string>(1 + rawDevices.Count) { _offLabelProvider() };
        foreach (var dev in rawDevices)
            desired.Add($"MIDI: {dev}");

        if (!System.Linq.Enumerable.SequenceEqual(DeviceNames, desired))
        {
            _suppressSelectionApply = true;
            try
            {
                int common = Math.Min(DeviceNames.Count, desired.Count);
                for (int i = 0; i < common; i++)
                {
                    if (!string.Equals(DeviceNames[i], desired[i], StringComparison.Ordinal))
                        DeviceNames[i] = desired[i];
                }
                while (DeviceNames.Count < desired.Count)
                    DeviceNames.Add(desired[DeviceNames.Count]);
                while (DeviceNames.Count > desired.Count)
                    DeviceNames.RemoveAt(DeviceNames.Count - 1);
            }
            finally
            {
                _suppressSelectionApply = false;
            }
        }

        int nextIndex = 0;
        if (!string.IsNullOrEmpty(prevName))
        {
            int matched = rawDevices.FindIndex(d => string.Equals(d, prevName, StringComparison.Ordinal));
            if (matched >= 0)
                nextIndex = matched + 1;
        }
        else if (prevIndex > 0 && prevIndex < DeviceNames.Count)
        {
            nextIndex = prevIndex;
        }

        if (nextIndex == 0 && prevIndex > 0)
        {
            CloseDevice();
            _selectedDeviceName = null;
            _selectedDeviceIndex = 0;
        }
        else if (nextIndex > 0)
        {
            _selectedDeviceName = rawDevices[nextIndex - 1];
            if (nextIndex != prevIndex)
            {
                if (OpenDevice(nextIndex - 1))
                {
                    _selectedDeviceIndex = nextIndex;
                }
                else
                {
                    CloseDevice();
                    _selectedDeviceName = null;
                    _selectedDeviceIndex = 0;
                }
            }
        }
        else
        {
            _selectedDeviceIndex = 0;
            _selectedDeviceName = null;
        }

        SelectedDeviceIndexChanged?.Invoke(_selectedDeviceIndex);
        DevicesRefreshed?.Invoke();
    }

    private void ApplyDeviceSelection(int index)
    {
        if (index <= 0)
        {
            CloseDevice();
            _selectedDeviceIndex = 0;
            _selectedDeviceName = null;
            SelectedDeviceIndexChanged?.Invoke(0);
            return;
        }

        var rawName = DeviceNames[index];
        var candidateName = rawName.StartsWith("MIDI: ", StringComparison.Ordinal)
            ? rawName[6..]
            : rawName;
        if (!OpenDevice(index - 1))
        {
            CloseDevice();
            _selectedDeviceIndex = 0;
            _selectedDeviceName = null;
            SelectedDeviceIndexChanged?.Invoke(0);
            return;
        }

        _selectedDeviceName = candidateName;
        _selectedDeviceIndex = index;
        SelectedDeviceIndexChanged?.Invoke(index);
    }

    private bool OpenDevice(int deviceIndex)
    {
        if (_openDeviceOverride is not null)
            return _openDeviceOverride(deviceIndex);
        return Open(deviceIndex);
    }

    private void CloseDevice()
    {
        if (_closeDeviceOverride is not null)
        {
            _closeDeviceOverride();
            return;
        }
        Close();
    }

    public static List<string> ListDeviceNames()
    {
        var list = new List<string>();
        if (!OperatingSystem.IsWindows())
            return list;
        try
        {
            uint count = midiInGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf<MidiInCapsW>();
            for (uint i = 0; i < count; i++)
            {
                if (midiInGetDevCapsW((UIntPtr)i, out var caps, capsSize) == 0 && !string.IsNullOrWhiteSpace(caps.Pname))
                    list.Add(caps.Pname.Trim());
                else
                    list.Add($"MIDI In #{i + 1}");
            }
        }
        catch
        {
            // Ignore platform / driver issues cleanly
        }
        return list;
    }

    public bool Open(int deviceIndex)
    {
        Close();
        if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            return false;
        if (!OperatingSystem.IsWindows() || deviceIndex < 0)
            return false;
        try
        {
            if (midiInOpen(out IntPtr handle, (uint)deviceIndex, _callback, IntPtr.Zero, CallbackFunction) != 0)
                return false;

            Interlocked.Exchange(ref _handle, handle);
            if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0 || midiInStart(handle) != 0)
            {
                Close();
                return false;
            }
            return true;
        }
        catch
        {
            Close();
            return false;
        }
    }

    public void Close()
    {
        IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle == IntPtr.Zero) return;
        try
        {
            midiInStop(handle);
            midiInReset(handle);
            midiInClose(handle);
        }
        catch
        {
            // Ignore shutdown driver errors
        }
    }

    /// <summary>Decodes a 32-bit WinMM short MIDI message into Note-On / Note-Off pitch and velocity.</summary>
    public static bool TryDecodeShortMessage(uint dwParam1, out bool isNoteOn, out int midiPitch, out int velocity)
    {
        byte status = (byte)(dwParam1 & 0xFF);
        byte data1 = (byte)((dwParam1 >> 8) & 0xFF);
        byte data2 = (byte)((dwParam1 >> 16) & 0xFF);
        byte cmd = (byte)(status & 0xF0);

        if (cmd == 0x90)
        {
            midiPitch = data1 & 0x7F;
            velocity = data2 & 0x7F;
            isNoteOn = velocity > 0;
            return true;
        }
        if (cmd == 0x80)
        {
            midiPitch = data1 & 0x7F;
            velocity = 0;
            isNoteOn = false;
            return true;
        }

        isNoteOn = false;
        midiPitch = 0;
        velocity = 0;
        return false;
    }

    /// <summary>Decodes and dispatches a 32-bit WinMM short MIDI message to NoteOn / NoteOff subscribers.</summary>
    public void ProcessShortMessage(uint dwParam1)
    {
        if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            return;
        if (!TryDecodeShortMessage(dwParam1, out bool isNoteOn, out int pitch, out int vel))
            return;
        try
        {
            if (isNoteOn)
                NoteOn?.Invoke(pitch, vel);
            else
                NoteOff?.Invoke(pitch);
        }
        catch
        {
            // Never allow subscriber exceptions to escape onto the unmanaged WinMM callback thread
        }
    }

    private void OnMidiInMessage(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, uint dwParam1, uint dwParam2)
    {
        if (wMsg != MimData)
            return;
        ProcessShortMessage(dwParam1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Close();
    }
}
