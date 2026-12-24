using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia.Controls;
using Tmds.DBus.Protocol;

namespace ChipForge.Gui.Services.MediaTransport;

/// <summary>
/// Linux MPRIS v2 media integration over the D-Bus session bus (<c>org.mpris.MediaPlayer2.Player</c>)
/// powered by <c>Tmds.DBus.Protocol</c> so GNOME/KDE/Wayland media widgets and hardware media keys
/// control ChipForge Studio cleanly. Fails silently when no session bus is present.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxMprisMediaTransportService : IMediaTransportService
{
    private const string ObjectPath = "/org/mpris/MediaPlayer2";
    private const string RootInterface = "org.mpris.MediaPlayer2";
    private const string PlayerInterface = "org.mpris.MediaPlayer2.Player";
    private const string PropsInterface = "org.freedesktop.DBus.Properties";
    private const string ServiceName = "org.mpris.MediaPlayer2.chipforgestudio";

    private readonly object _stateLock = new();
    private DBusConnection? _connection;
    private bool _connecting;
    private bool _disposed;
    private bool _isPlaying;
    private bool _hasMedia;
    private string _title = "ChipForge Studio";
    private long _lengthUs;
    private long _positionUs;

    public event Action? PlayPauseRequested;
    public event Action? StopRequested;
    public event Action? PreviousRequested;

    public void Initialize(Window window)
    {
        lock (_stateLock)
        {
            if (_disposed || _connecting || _connection is not null)
                return;
            _connecting = true;
        }

        _ = ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        DBusConnection? conn = null;
        try
        {
            string? address = DBusAddress.Session;
            if (string.IsNullOrWhiteSpace(address))
                return;

            conn = new DBusConnection(address);
            await conn.ConnectAsync().ConfigureAwait(false);
            lock (_stateLock)
            {
                if (_disposed)
                {
                    conn.Dispose();
                    conn = null;
                    return;
                }
            }

            conn.AddMethodHandler(new MprisHandler(this));
            await conn.RequestNameAsync(ServiceName, RequestNameOptions.Default).ConfigureAwait(false);

            bool assigned = false;
            lock (_stateLock)
            {
                if (!_disposed)
                {
                    _connection = conn;
                    conn = null;
                    assigned = true;
                }
            }
            if (!assigned)
            {
                conn?.Dispose();
                conn = null;
                return;
            }
            EmitPropertiesChanged();
        }
        catch
        {
            conn?.Dispose();
            // Headless or session-bus-less environment: remain a harmless no-op.
        }
        finally
        {
            lock (_stateLock)
                _connecting = false;
        }
    }

    public void UpdateLabels(string playLabel, string pauseLabel, string stopLabel, string rewindLabel)
    {
        // MPRIS v2 relies on standardized desktop environment icons/labels.
    }

    public void UpdateState(bool isPlaying, bool hasMedia, string? title, double positionSec, double durationSec)
    {
        string effTitle = string.IsNullOrWhiteSpace(title) ? "ChipForge Studio" : title.Trim();
        long effLenUs = durationSec > 0 ? (long)Math.Round(durationSec * 1_000_000.0) : 0L;
        long effPosUs = positionSec > 0 ? (long)Math.Round(positionSec * 1_000_000.0) : 0L;

        bool changed;
        lock (_stateLock)
        {
            _positionUs = effPosUs;
            changed = _isPlaying != isPlaying || _hasMedia != hasMedia || _title != effTitle || _lengthUs != effLenUs;
            _isPlaying = isPlaying;
            _hasMedia = hasMedia;
            _title = effTitle;
            _lengthUs = effLenUs;
        }

        if (changed)
            EmitPropertiesChanged();
    }

    private static string FormatPlaybackStatus(bool hasMedia, bool isPlaying) =>
        !hasMedia ? "Stopped" : (isPlaying ? "Playing" : "Paused");

    private (bool IsPlaying, bool HasMedia, string Title, long LengthUs, long PositionUs) SnapshotState()
    {
        lock (_stateLock)
            return (_isPlaying, _hasMedia, _title, _lengthUs, _positionUs);
    }

    private void EmitPropertiesChanged()
    {
        DBusConnection? conn;
        bool isPlaying;
        bool hasMedia;
        string title;
        long lengthUs;
        lock (_stateLock)
        {
            if (_disposed || _connection is null)
                return;
            conn = _connection;
            isPlaying = _isPlaying;
            hasMedia = _hasMedia;
            title = _title;
            lengthUs = _lengthUs;
        }

        try
        {
            using var writer = conn.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: ObjectPath,
                @interface: PropsInterface,
                member: "PropertiesChanged",
                signature: "sa{sv}as");
            writer.WriteString(PlayerInterface);
            var dict = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("PlaybackStatus");
            writer.WriteVariant(VariantValue.String(FormatPlaybackStatus(hasMedia, isPlaying)));
            writer.WriteDictionaryEntryStart();
            writer.WriteString("CanPlay");
            writer.WriteVariant(VariantValue.Bool(hasMedia));
            writer.WriteDictionaryEntryStart();
            writer.WriteString("CanPause");
            writer.WriteVariant(VariantValue.Bool(hasMedia));
            writer.WriteDictionaryEntryStart();
            writer.WriteString("CanGoPrevious");
            writer.WriteVariant(VariantValue.Bool(hasMedia));
            writer.WriteDictionaryEntryStart();
            writer.WriteString("CanControl");
            writer.WriteVariant(VariantValue.Bool(true));
            writer.WriteDictionaryEntryStart();
            writer.WriteString("Metadata");
            writer.WriteVariant(BuildMetadataVariant(title, lengthUs));
            writer.WriteDictionaryEnd(dict);
            var inv = writer.WriteArrayStart(DBusType.String);
            writer.WriteArrayEnd(inv);
            conn.TrySendMessage(writer.CreateMessage());
        }
        catch
        {
            // Ignore transient D-Bus disconnects.
        }
    }

    private static VariantValue BuildMetadataVariant(string title, long lengthUs)
    {
        var dict = new Dict<string, VariantValue>
        {
            ["mpris:trackid"] = VariantValue.ObjectPath("/org/mpris/MediaPlayer2/CurrentTrack"),
            ["xesam:title"] = VariantValue.String(title),
            ["mpris:length"] = VariantValue.Int64(lengthUs),
        };
        return dict;
    }

    public void Dispose()
    {
        DBusConnection? conn;
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            conn = _connection;
            _connection = null;
        }
        conn?.Dispose();
    }

    private sealed class MprisHandler(LinuxMprisMediaTransportService owner) : IPathMethodHandler
    {
        public string Path => ObjectPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var req = context.Request;
            string? iface = req.InterfaceAsString;
            string? member = req.MemberAsString;

            if (iface == PlayerInterface)
            {
                switch (member)
                {
                    case "PlayPause":
                        owner.PlayPauseRequested?.Invoke();
                        ReplyEmpty(context);
                        return default;
                    case "Play":
                        if (!owner.SnapshotState().IsPlaying) owner.PlayPauseRequested?.Invoke();
                        ReplyEmpty(context);
                        return default;
                    case "Pause":
                        if (owner.SnapshotState().IsPlaying) owner.PlayPauseRequested?.Invoke();
                        ReplyEmpty(context);
                        return default;
                    case "Stop":
                        owner.StopRequested?.Invoke();
                        ReplyEmpty(context);
                        return default;
                    case "Previous":
                        owner.PreviousRequested?.Invoke();
                        ReplyEmpty(context);
                        return default;
                    case "Next":
                        ReplyEmpty(context);
                        return default;
                }
            }
            else if (iface == RootInterface && member is "Raise" or "Quit")
            {
                ReplyEmpty(context);
                return default;
            }
            else if (iface == PropsInterface)
            {
                if (member == "Get")
                {
                    var r = req.GetBodyReader();
                    string propIface = r.ReadString();
                    string propName = r.ReadString();
                    var val = ReadProperty(propIface, propName);
                    if (val is not null)
                    {
                        using var w = context.CreateReplyWriter("v");
                        w.WriteVariant(val.Value);
                        context.Reply(w.CreateMessage());
                    }
                    else
                    {
                        context.ReplyUnknownMethodError();
                    }
                    return default;
                }
                if (member == "GetAll")
                {
                    var r = req.GetBodyReader();
                    string propIface = r.ReadString();
                    using var w = context.CreateReplyWriter("a{sv}");
                    WriteAllProperties(w, propIface);
                    context.Reply(w.CreateMessage());
                    return default;
                }
                if (member == "Set")
                {
                    ReplyEmpty(context);
                    return default;
                }
            }

            context.ReplyUnknownMethodError();
            return default;
        }

        private VariantValue? ReadProperty(string iface, string name)
        {
            if (iface == RootInterface)
            {
                return name switch
                {
                    "CanQuit" => VariantValue.Bool(false),
                    "CanRaise" => VariantValue.Bool(false),
                    "HasTrackList" => VariantValue.Bool(false),
                    "Identity" => VariantValue.String("ChipForge Studio"),
                    "DesktopEntry" => VariantValue.String("chipforge-studio"),
                    _ => (VariantValue?)null,
                };
            }
            if (iface == PlayerInterface)
            {
                var snap = owner.SnapshotState();
                return name switch
                {
                    "PlaybackStatus" => VariantValue.String(FormatPlaybackStatus(snap.HasMedia, snap.IsPlaying)),
                    "LoopStatus" => VariantValue.String("None"),
                    "Rate" => VariantValue.Double(1.0),
                    "Shuffle" => VariantValue.Bool(false),
                    "Metadata" => BuildMetadataVariant(snap.Title, snap.LengthUs),
                    "Volume" => VariantValue.Double(1.0),
                    "Position" => VariantValue.Int64(snap.PositionUs),
                    "MinimumRate" => VariantValue.Double(0.5),
                    "MaximumRate" => VariantValue.Double(2.0),
                    "CanGoNext" => VariantValue.Bool(false),
                    "CanGoPrevious" => VariantValue.Bool(snap.HasMedia),
                    "CanPlay" => VariantValue.Bool(snap.HasMedia),
                    "CanPause" => VariantValue.Bool(snap.HasMedia),
                    "CanSeek" => VariantValue.Bool(false),
                    "CanControl" => VariantValue.Bool(true),
                    _ => (VariantValue?)null,
                };
            }
            return null;
        }

        private void WriteAllProperties(MessageWriter w, string iface)
        {
            var dict = w.WriteDictionaryStart();
            if (iface == RootInterface)
            {
                WriteEntry(w, "CanQuit", VariantValue.Bool(false));
                WriteEntry(w, "CanRaise", VariantValue.Bool(false));
                WriteEntry(w, "HasTrackList", VariantValue.Bool(false));
                WriteEntry(w, "Identity", VariantValue.String("ChipForge Studio"));
                WriteEntry(w, "DesktopEntry", VariantValue.String("chipforge-studio"));
            }
            else if (iface == PlayerInterface)
            {
                var snap = owner.SnapshotState();
                WriteEntry(w, "PlaybackStatus", VariantValue.String(FormatPlaybackStatus(snap.HasMedia, snap.IsPlaying)));
                WriteEntry(w, "LoopStatus", VariantValue.String("None"));
                WriteEntry(w, "Rate", VariantValue.Double(1.0));
                WriteEntry(w, "Shuffle", VariantValue.Bool(false));
                WriteEntry(w, "Metadata", BuildMetadataVariant(snap.Title, snap.LengthUs));
                WriteEntry(w, "Volume", VariantValue.Double(1.0));
                WriteEntry(w, "Position", VariantValue.Int64(snap.PositionUs));
                WriteEntry(w, "MinimumRate", VariantValue.Double(0.5));
                WriteEntry(w, "MaximumRate", VariantValue.Double(2.0));
                WriteEntry(w, "CanGoNext", VariantValue.Bool(false));
                WriteEntry(w, "CanGoPrevious", VariantValue.Bool(snap.HasMedia));
                WriteEntry(w, "CanPlay", VariantValue.Bool(snap.HasMedia));
                WriteEntry(w, "CanPause", VariantValue.Bool(snap.HasMedia));
                WriteEntry(w, "CanSeek", VariantValue.Bool(false));
                WriteEntry(w, "CanControl", VariantValue.Bool(true));
            }
            w.WriteDictionaryEnd(dict);
        }

        private static void WriteEntry(MessageWriter w, string key, VariantValue val)
        {
            w.WriteDictionaryEntryStart();
            w.WriteString(key);
            w.WriteVariant(val);
        }

        private static void ReplyEmpty(MethodContext context)
        {
            using var w = context.CreateReplyWriter(null);
            context.Reply(w.CreateMessage());
        }
    }
}
