using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;

namespace ChipForge.Gui.Services.MediaTransport;

/// <summary>
/// macOS Now Playing / Control Center integration using pure <c>libobjc</c> runtime calls to
/// <c>MPNowPlayingInfoCenter</c> and <c>MPRemoteCommandCenter</c> (zero macOS SDK / multi-TFM needed).
/// Safe no-op if MediaPlayer.framework is unavailable.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacOsMediaTransportService : IMediaTransportService
{
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private const string MediaPlayerPath = "/System/Library/Frameworks/MediaPlayer.framework/MediaPlayer";

    private bool _initialized;
    private bool _disposed;
    private IntPtr _nowPlayingCenter;
    private IntPtr _titleKey;
    private IntPtr _durationKey;
    private IntPtr _elapsedKey;
    private IntPtr _rateKey;

    private bool _isPlaying;
    private bool _hasMedia;
    private string _title = "ChipForge Studio";
    private double _durationSec;

    public event Action? PlayPauseRequested { add { } remove { } }
    public event Action? StopRequested { add { } remove { } }
    public event Action? PreviousRequested { add { } remove { } }

    public void Initialize(Window window)
    {
        if (_disposed || _initialized)
            return;

        try
        {
            if (!NativeLibrary.TryLoad(MediaPlayerPath, out _))
                return;

            IntPtr centerCls = objc_getClass("MPNowPlayingInfoCenter");
            if (centerCls == IntPtr.Zero)
                return;

            _nowPlayingCenter = objc_msgSend_retPtr(centerCls, sel_registerName("defaultCenter"));
            if (_nowPlayingCenter == IntPtr.Zero)
                return;

            _titleKey = MakeRetainedNSString("title");
            _durationKey = MakeRetainedNSString("playbackDuration");
            _elapsedKey = MakeRetainedNSString("MPNowPlayingInfoPropertyElapsedPlaybackTime");
            _rateKey = MakeRetainedNSString("MPNowPlayingInfoPropertyPlaybackRate");

            if (_titleKey == IntPtr.Zero || _durationKey == IntPtr.Zero
                || _elapsedKey == IntPtr.Zero || _rateKey == IntPtr.Zero)
            {
                ReleaseRetainedKeys();
                _nowPlayingCenter = IntPtr.Zero;
                return;
            }

            _initialized = true;
            // Remote command handler registration via Objective-C blocks is left ready for a native bridge
            // so macOS never risks unstable unmanaged-closure block layouts across ARM64/x64 ABIs.
        }
        catch
        {
            ReleaseRetainedKeys();
            _nowPlayingCenter = IntPtr.Zero;
            _initialized = false;
        }
    }

    public void UpdateLabels(string playLabel, string pauseLabel, string stopLabel, string rewindLabel)
    {
        // macOS Control Center renders localized system media icons automatically.
    }

    public void UpdateState(bool isPlaying, bool hasMedia, string? title, double positionSec, double durationSec)
    {
        if (_disposed || !_initialized || _nowPlayingCenter == IntPtr.Zero)
            return;

        string effTitle = string.IsNullOrWhiteSpace(title) ? "ChipForge Studio" : title.Trim();
        double effDur = Math.Max(0.0, durationSec);
        if (_isPlaying == isPlaying && _hasMedia == hasMedia && _title == effTitle
            && Math.Abs(_durationSec - effDur) < 0.05)
            return;

        _isPlaying = isPlaying;
        _hasMedia = hasMedia;
        _title = effTitle;
        _durationSec = effDur;

        try
        {
            if (!hasMedia)
            {
                objc_msgSend_ptr(_nowPlayingCenter, sel_registerName("setNowPlayingInfo:"), IntPtr.Zero);
                return;
            }

            IntPtr dictCls = objc_getClass("NSMutableDictionary");
            if (dictCls == IntPtr.Zero)
                return;
            IntPtr dict = objc_msgSend_retPtr(dictCls, sel_registerName("dictionary"));
            if (dict == IntPtr.Zero)
                return;
            IntPtr selSetObj = sel_registerName("setObject:forKey:");

            IntPtr nsTitle = MakeNSString(effTitle);
            IntPtr nsDur = MakeNSNumberDouble(effDur);
            IntPtr nsElapsed = MakeNSNumberDouble(Math.Max(0.0, positionSec));
            IntPtr nsRate = MakeNSNumberDouble(isPlaying ? 1.0 : 0.0);

            if (nsTitle != IntPtr.Zero && _titleKey != IntPtr.Zero)
                objc_msgSend_ptrPtr(dict, selSetObj, nsTitle, _titleKey);
            if (nsDur != IntPtr.Zero && _durationKey != IntPtr.Zero)
                objc_msgSend_ptrPtr(dict, selSetObj, nsDur, _durationKey);
            if (nsElapsed != IntPtr.Zero && _elapsedKey != IntPtr.Zero)
                objc_msgSend_ptrPtr(dict, selSetObj, nsElapsed, _elapsedKey);
            if (nsRate != IntPtr.Zero && _rateKey != IntPtr.Zero)
                objc_msgSend_ptrPtr(dict, selSetObj, nsRate, _rateKey);

            objc_msgSend_ptr(_nowPlayingCenter, sel_registerName("setNowPlayingInfo:"), dict);
        }
        catch
        {
            // Ignore transient MediaPlayer errors on unsupported macOS versions.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_initialized && _nowPlayingCenter != IntPtr.Zero)
        {
            try
            {
                objc_msgSend_ptr(_nowPlayingCenter, sel_registerName("setNowPlayingInfo:"), IntPtr.Zero);
            }
            catch { }
        }
        ReleaseRetainedKeys();
        _nowPlayingCenter = IntPtr.Zero;
        _initialized = false;
    }

    private void ReleaseRetainedKeys()
    {
        IntPtr selRelease = sel_registerName("release");
        if (_titleKey != IntPtr.Zero) { objc_msgSend_void(_titleKey, selRelease); _titleKey = IntPtr.Zero; }
        if (_durationKey != IntPtr.Zero) { objc_msgSend_void(_durationKey, selRelease); _durationKey = IntPtr.Zero; }
        if (_elapsedKey != IntPtr.Zero) { objc_msgSend_void(_elapsedKey, selRelease); _elapsedKey = IntPtr.Zero; }
        if (_rateKey != IntPtr.Zero) { objc_msgSend_void(_rateKey, selRelease); _rateKey = IntPtr.Zero; }
    }

    private static IntPtr MakeRetainedNSString(string text)
    {
        IntPtr s = MakeNSString(text);
        return s != IntPtr.Zero ? objc_msgSend_retPtr(s, sel_registerName("retain")) : IntPtr.Zero;
    }

    private static IntPtr MakeNSString(string text)
    {
        IntPtr cls = objc_getClass("NSString");
        IntPtr utf8 = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return objc_msgSend_retPtr_ptr(cls, sel_registerName("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    private static IntPtr MakeNSNumberDouble(double value)
    {
        IntPtr cls = objc_getClass("NSNumber");
        return objc_msgSend_retPtr_double(cls, sel_registerName("numberWithDouble:"), value);
    }

    [DllImport(ObjCLib)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjCLib)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_retPtr(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_retPtr_ptr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_retPtr_double(IntPtr receiver, IntPtr selector, double arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_ptr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_ptrPtr(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);
}
