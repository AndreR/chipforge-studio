using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

/// <summary>
/// The SoundFont MIDI preview must receive the controllers, pitch bends and drum keys of the source file;
/// without them it sounds different from any regular MIDI player (volume automation, pedal, bends, drum kit).
/// </summary>
public sealed class MidiPreviewControllerTests
{
    private static byte[] BuildSmf()
    {
        var trk = new List<byte>();
        void Ev(params byte[] b) => trk.AddRange(b);

        Ev(0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20);        // tempo 500000 us
        Ev(0x00, 0xB0, 0x07, 0x28);                           // ch0 CC7 = 40
        Ev(0x00, 0xB0, 0x14, 0x05);                           // ch0 CC20 (not a playback controller)
        Ev(0x00, 0xC0, 0x05);                                 // ch0 program 5
        Ev(0x00, 0x90, 0x3C, 0x64);                           // ch0 note on C4
        Ev(0x78, 0xB0, 0x0B, 0x50);                           // tick 120: ch0 CC11 = 80
        Ev(0x00, 0xE0, 0x00, 0x50);                           // tick 120: ch0 pitch bend raw 0x50<<7 = 10240
        Ev(0x82, 0x68, 0x80, 0x3C, 0x00);                     // tick 480: note off
        Ev(0x00, 0x99, 0x26, 0x64);                           // ch9 snare (GM key 38)
        Ev(0x78, 0x89, 0x26, 0x00);                           // tick 600: snare off
        Ev(0x00, 0xFF, 0x2F, 0x00);

        var file = new List<byte>();
        file.AddRange("MThd"u8.ToArray());
        file.AddRange([0, 0, 0, 6, 0, 0, 0, 1, 0x01, 0xE0]);   // format 0, 1 track, 480 ticks/quarter
        file.AddRange("MTrk"u8.ToArray());
        int len = trk.Count;
        file.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
        file.AddRange(trk);
        return [.. file];
    }

    private static ParsedMidi Parse()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cf_midi_preview_{Guid.NewGuid():N}.mid");
        File.WriteAllBytes(path, BuildSmf());
        try
        {
            return MidiParser.ParseMidiFull(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ParseMidiFull_KeepsChannelControllersAndPitchBendWithTicks()
    {
        var midi = Parse();

        Assert.Equal(midi.Tracks.Count, midi.TrackChannels.Count);
        Assert.Equal(midi.Tracks.Count, midi.TrackChannelEvents.Count);

        int melodic = midi.TrackChannels.IndexOf(0);
        Assert.True(melodic >= 0);
        var ev = midi.TrackChannelEvents[melodic];

        Assert.Contains(new MidiChannelEvent(0, false, 7, 40), ev);
        Assert.Contains(new MidiChannelEvent(120, false, 11, 80), ev);
        Assert.Contains(new MidiChannelEvent(120, true, 0, 10240), ev);
        Assert.DoesNotContain(ev, e => !e.IsPitchBend && e.Number == 20);
    }

    [Fact]
    public void PercussionNotes_SendTheOriginalDrumKeyToTheSoundFont()
    {
        var midi = Parse();
        int drums = midi.TrackChannels.IndexOf(9);
        Assert.True(drums >= 0);
        var snare = Assert.Single(midi.Tracks[drums]);

        Assert.Equal(38, snare.RawDrumNote);
        Assert.NotEqual(38, snare.Pitch);
        Assert.Equal(38, PreviewAudioService.ResolveMidiPreviewPitch(snare, isPerc: true));
    }

    [Fact]
    public void MelodicNotes_KeepTheirPitch()
    {
        var midi = Parse();
        var note = Assert.Single(midi.Tracks[midi.TrackChannels.IndexOf(0)]);
        Assert.Equal(60, PreviewAudioService.ResolveMidiPreviewPitch(note, isPerc: false));
    }

    [Fact]
    public void BuildMidiPreviewControls_MapsTicksToSecondsAndTargetsTheSynthChannel()
    {
        var events = new List<MidiChannelEvent>
        {
            new(0, false, 7, 40),
            new(480, true, 0, 12000),
        };

        var ctrls = PreviewAudioService.BuildMidiPreviewControls(events, synthChannel: 4, tick => tick / 480.0 * 0.5).ToList();

        Assert.Equal(2, ctrls.Count);
        Assert.Equal((0.0f, 4, NativeMidiPreviewCtrl.KindControlChange, 7, 40),
            (ctrls[0].TimeSec, ctrls[0].Channel, ctrls[0].Kind, ctrls[0].Number, ctrls[0].Value));
        Assert.Equal((0.5f, 4, NativeMidiPreviewCtrl.KindPitchBend, 0, 12000),
            (ctrls[1].TimeSec, ctrls[1].Channel, ctrls[1].Kind, ctrls[1].Number, ctrls[1].Value));
    }

    /// <summary>Format-1 file: track 1 carries only channel state, track 2 only the notes of the same channel.</summary>
    private static string WriteFormat1WithSeparateControlTrack()
    {
        static List<byte> Track(params byte[][] events)
        {
            var body = new List<byte>();
            foreach (var e in events)
                body.AddRange(e);
            body.AddRange([0x00, 0xFF, 0x2F, 0x00]);
            var t = new List<byte>("MTrk"u8.ToArray());
            int len = body.Count;
            t.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
            t.AddRange(body);
            return t;
        }

        var control = Track(
            [0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20],
            [0x00, 0xB0, 0x07, 0x28],                  // ch0 CC7 = 40
            [0x78, 0xE0, 0x00, 0x50]);                 // tick 120: ch0 pitch bend raw 10240
        var notes = Track(
            [0x00, 0xC0, 0x05],
            [0x00, 0x90, 0x3C, 0x03],                  // velocity 3: below the SID conversion's audibility gate
            [0x78, 0x80, 0x3C, 0x00],                  // off at tick 120
            [0x00, 0x90, 0x3E, 0x64],                  // velocity 100
            [0x78, 0x80, 0x3E, 0x00]);

        var file = new List<byte>("MThd"u8.ToArray());
        file.AddRange([0, 0, 0, 6, 0, 1, 0, 2, 0x01, 0xE0]);
        file.AddRange(control);
        file.AddRange(notes);

        string path = Path.Combine(Path.GetTempPath(), $"cf_midi_preview_f1_{Guid.NewGuid():N}.mid");
        File.WriteAllBytes(path, [.. file]);
        return path;
    }

    [Fact]
    public void ParseMidiFull_DefaultDropsInaudibleNotes_PreviewKeepsThem()
    {
        string path = WriteFormat1WithSeparateControlTrack();
        try
        {
            var conversion = MidiParser.ParseMidiFull(path);
            var preview = MidiParser.ParseMidiFull(path, includeInaudibleNotes: true);

            Assert.Equal(1, conversion.Tracks.Sum(t => t.Count));
            Assert.Equal(2, preview.Tracks.Sum(t => t.Count));
            Assert.Contains(preview.Tracks.SelectMany(t => t), n => n.Velocity == 3);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ParseMidiFull_ChannelStateFromAnotherFileTrackReachesTheNotesChannel()
    {
        string path = WriteFormat1WithSeparateControlTrack();
        try
        {
            var midi = MidiParser.ParseMidiFull(path, includeInaudibleNotes: true);
            int idx = midi.TrackChannels.IndexOf(0);
            Assert.True(idx >= 0);
            var ev = midi.TrackChannelEvents[idx];

            Assert.Contains(new MidiChannelEvent(0, false, 7, 40), ev);
            Assert.Contains(new MidiChannelEvent(120, true, 0, 10240), ev);
            Assert.True(ev.Zip(ev.Skip(1), (a, b) => a.Tick <= b.Tick).All(x => x), "events must be tick-ordered");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ParseMidiFull_PropagatesFormat1SetupTrackProgramChangeAndPedals()
    {
        static List<byte> Track(params byte[][] events)
        {
            var body = new List<byte>();
            foreach (var e in events)
                body.AddRange(e);
            body.AddRange([0x00, 0xFF, 0x2F, 0x00]);
            var t = new List<byte>("MTrk"u8.ToArray());
            int len = body.Count;
            t.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
            t.AddRange(body);
            return t;
        }

        var setup = Track(
            [0x00, 0xC0, 0x28],       // ch0 program 40 (Violin) in setup track
            [0x00, 0xB0, 0x42, 0x7F], // CC66 sostenuto on
            [0x00, 0xB0, 0x43, 0x7F], // CC67 soft pedal on
            [0x00, 0xB0, 0x05, 0x18], // CC5 portamento time
            [0x00, 0xB0, 0x41, 0x7F], // CC65 portamento on
            [0x00, 0xB0, 0x54, 0x3C]); // CC84 portamento control
        var notes = Track(
            [0x00, 0x90, 0x40, 0x64],
            [0x78, 0x80, 0x40, 0x00]);

        var file = new List<byte>("MThd"u8.ToArray());
        file.AddRange([0, 0, 0, 6, 0, 1, 0, 2, 0x01, 0xE0]);
        file.AddRange(setup);
        file.AddRange(notes);

        string path = Path.Combine(Path.GetTempPath(), $"cf_midi_setup_{Guid.NewGuid():N}.mid");
        File.WriteAllBytes(path, [.. file]);
        try
        {
            var midi = MidiParser.ParseMidiFull(path, includeInaudibleNotes: true);
            int idx = midi.TrackChannels.IndexOf(0);
            Assert.True(idx >= 0);
            Assert.Equal(40, Assert.Single(midi.Tracks[idx]).Program);
            var ev = midi.TrackChannelEvents[idx];
            Assert.Contains(new MidiChannelEvent(0, false, 66, 127), ev);
            Assert.Contains(new MidiChannelEvent(0, false, 67, 127), ev);
            Assert.Contains(new MidiChannelEvent(0, false, 5, 24), ev);
            Assert.Contains(new MidiChannelEvent(0, false, 65, 127), ev);
            Assert.Contains(new MidiChannelEvent(0, false, 84, 60), ev);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
