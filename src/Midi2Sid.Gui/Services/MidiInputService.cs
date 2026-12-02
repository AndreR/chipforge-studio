using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Midi2Sid.Gui.Services;

/// <summary>
/// Lightweight, dependency-free Windows Multimedia (winmm.dll) MIDI-In listener for
/// live USB-MIDI keyboard step- and real-time recording into the Tracker and Synth.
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
    private IntPtr _handle;

    public MidiInputService()
    {
        _callback = OnMidiInMessage;
    }

    public event Action<int, int>? NoteOn;
    public event Action<int>? NoteOff;

    public bool IsOpen => _handle != IntPtr.Zero;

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
        if (!OperatingSystem.IsWindows() || deviceIndex < 0)
            return false;
        try
        {
            if (midiInOpen(out _handle, (uint)deviceIndex, _callback, IntPtr.Zero, CallbackFunction) != 0)
            {
                _handle = IntPtr.Zero;
                return false;
            }
            if (midiInStart(_handle) != 0)
            {
                Close();
                return false;
            }
            return true;
        }
        catch
        {
            _handle = IntPtr.Zero;
            return false;
        }
    }

    public void Close()
    {
        if (_handle == IntPtr.Zero) return;
        try
        {
            midiInStop(_handle);
            midiInReset(_handle);
            midiInClose(_handle);
        }
        catch
        {
            // Ignore shutdown driver errors
        }
        finally
        {
            _handle = IntPtr.Zero;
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

    private void OnMidiInMessage(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, uint dwParam1, uint dwParam2)
    {
        if (wMsg != MimData) return;
        if (!TryDecodeShortMessage(dwParam1, out bool isNoteOn, out int pitch, out int vel))
            return;
        if (isNoteOn)
            NoteOn?.Invoke(pitch, vel);
        else
            NoteOff?.Invoke(pitch);
    }

    public void Dispose() => Close();
}
