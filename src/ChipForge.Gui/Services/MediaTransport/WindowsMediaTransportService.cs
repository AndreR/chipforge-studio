using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using SkiaSharp;

namespace ChipForge.Gui.Services.MediaTransport;

/// <summary>
/// Windows 7/10/11 taskbar thumbnail toolbar (<c>ITaskbarList3::ThumbBarAddButtons</c>) providing
/// Rewind, Play/Pause, and Stop buttons rendered as crisp VFD-styled 16×16 <c>HICON</c> glyphs.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsMediaTransportService : IMediaTransportService
{
    private const uint IdRewind = 1001;
    private const uint IdPlayPause = 1002;
    private const uint IdStop = 1003;

    private const uint WmCommand = 0x0111;
    private const uint ThbnClicked = 0x1800;

    private const uint ThbIcon = 0x00000002;
    private const uint ThbTooltip = 0x00000004;
    private const uint ThbFlags = 0x00000008;

    private const uint ThbfEnabled = 0x00000000;
    private const uint ThbfDisabled = 0x00000001;

    private Window? _window;
    private IntPtr _hwnd;
    private bool _buttonsAdded;
    private bool _disposed;
    private bool _isPlaying;
    private bool _hasMedia;

    private string _playLabel = "Play";
    private string _pauseLabel = "Pause";
    private string _stopLabel = "Stop";
    private string _rewindLabel = "Rewind";

    private IntPtr _iconPlay;
    private IntPtr _iconPause;
    private IntPtr _iconStop;
    private IntPtr _iconRewind;

    public event Action? PlayPauseRequested;
    public event Action? StopRequested;
    public event Action? PreviousRequested;

    public void Initialize(Window window)
    {
        if (_disposed || _window is not null)
            return;

        IntPtr hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        _window = window;
        _hwnd = hwnd;

        _iconRewind = CreateGlyphIcon(GlyphKind.Rewind, new SKColor(0x5B, 0xE7, 0xD6));
        _iconPlay = CreateGlyphIcon(GlyphKind.Play, new SKColor(0xF5, 0x9E, 0x0B));
        _iconPause = CreateGlyphIcon(GlyphKind.Pause, new SKColor(0xF5, 0x9E, 0x0B));
        _iconStop = CreateGlyphIcon(GlyphKind.Stop, new SKColor(0x9A, 0xA6, 0xBA));

        Win32Properties.AddWndProcHookCallback(window, WndProcHook);

        var buttons = BuildButtons();
        _buttonsAdded = WindowsTaskbarProgress.TryAddThumbBarButtons(hwnd, buttons);
    }

    public void UpdateLabels(string playLabel, string pauseLabel, string stopLabel, string rewindLabel)
    {
        _playLabel = playLabel;
        _pauseLabel = pauseLabel;
        _stopLabel = stopLabel;
        _rewindLabel = rewindLabel;
        PushButtons();
    }

    public void UpdateState(bool isPlaying, bool hasMedia, string? title, double positionSec, double durationSec)
    {
        if (_disposed || !_buttonsAdded)
            return;
        if (_isPlaying == isPlaying && _hasMedia == hasMedia)
            return;
        _isPlaying = isPlaying;
        _hasMedia = hasMedia;
        PushButtons();
    }

    private void PushButtons()
    {
        if (_disposed || !_buttonsAdded || _hwnd == IntPtr.Zero)
            return;
        WindowsTaskbarProgress.TryUpdateThumbBarButtons(_hwnd, BuildButtons());
    }

    private ThumbButton[] BuildButtons()
    {
        uint flags = _hasMedia ? ThbfEnabled : ThbfDisabled;
        return
        [
            new ThumbButton
            {
                dwMask = ThbIcon | ThbTooltip | ThbFlags,
                iId = IdRewind,
                hIcon = _iconRewind,
                szTip = TruncateTip(_rewindLabel),
                dwFlags = flags,
            },
            new ThumbButton
            {
                dwMask = ThbIcon | ThbTooltip | ThbFlags,
                iId = IdPlayPause,
                hIcon = _isPlaying ? _iconPause : _iconPlay,
                szTip = TruncateTip(_isPlaying ? _pauseLabel : _playLabel),
                dwFlags = flags,
            },
            new ThumbButton
            {
                dwMask = ThbIcon | ThbTooltip | ThbFlags,
                iId = IdStop,
                hIcon = _iconStop,
                szTip = TruncateTip(_stopLabel),
                dwFlags = flags,
            },
        ];
    }

    private static string TruncateTip(string s) =>
        s.Length <= 255 ? s : s[..255];

    private IntPtr WndProcHook(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmCommand)
        {
            long wp = wParam.ToInt64();
            uint hi = (uint)((wp >> 16) & 0xFFFF);
            uint lo = (uint)(wp & 0xFFFF);
            if (hi == ThbnClicked)
            {
                switch (lo)
                {
                    case IdRewind:
                        PreviousRequested?.Invoke();
                        handled = true;
                        return IntPtr.Zero;
                    case IdPlayPause:
                        PlayPauseRequested?.Invoke();
                        handled = true;
                        return IntPtr.Zero;
                    case IdStop:
                        StopRequested?.Invoke();
                        handled = true;
                        return IntPtr.Zero;
                }
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_window is not null)
        {
            Win32Properties.RemoveWndProcHookCallback(_window, WndProcHook);
            _window = null;
        }
        _hwnd = IntPtr.Zero;
        _buttonsAdded = false;

        DestroyIconSafe(ref _iconRewind);
        DestroyIconSafe(ref _iconPlay);
        DestroyIconSafe(ref _iconPause);
        DestroyIconSafe(ref _iconStop);
    }

    private static void DestroyIconSafe(ref IntPtr hIcon)
    {
        if (hIcon != IntPtr.Zero)
        {
            DestroyIcon(hIcon);
            hIcon = IntPtr.Zero;
        }
    }

    private enum GlyphKind { Play, Pause, Stop, Rewind }

    private static IntPtr CreateGlyphIcon(GlyphKind kind, SKColor color)
    {
        const int size = 16;
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null)
            return IntPtr.Zero;

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true, Color = color, Style = SKPaintStyle.Fill };

        switch (kind)
        {
            case GlyphKind.Play:
                using (var p = new SKPath())
                {
                    p.MoveTo(4f, 2.5f);
                    p.LineTo(13.5f, 8f);
                    p.LineTo(4f, 13.5f);
                    p.Close();
                    canvas.DrawPath(p, paint);
                }
                break;
            case GlyphKind.Pause:
                canvas.DrawRoundRect(new SKRect(3.5f, 2.5f, 6.8f, 13.5f), 1f, 1f, paint);
                canvas.DrawRoundRect(new SKRect(9.2f, 2.5f, 12.5f, 13.5f), 1f, 1f, paint);
                break;
            case GlyphKind.Stop:
                canvas.DrawRoundRect(new SKRect(3.5f, 3.5f, 12.5f, 12.5f), 1.5f, 1.5f, paint);
                break;
            case GlyphKind.Rewind:
                canvas.DrawRoundRect(new SKRect(2.5f, 3f, 4.7f, 13f), 0.7f, 0.7f, paint);
                using (var p = new SKPath())
                {
                    p.MoveTo(13f, 3f);
                    p.LineTo(5.6f, 8f);
                    p.LineTo(13f, 13f);
                    p.Close();
                    canvas.DrawPath(p, paint);
                }
                break;
        }

        byte[] bgra = new byte[size * size * 4];
        var gc = GCHandle.Alloc(bgra, GCHandleType.Pinned);
        try
        {
            if (!surface.ReadPixels(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Unpremul), gc.AddrOfPinnedObject(), size * 4, 0, 0))
                return IntPtr.Zero;
        }
        finally
        {
            gc.Free();
        }

        var bi = new BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = size,
            biHeight = -size, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };

        IntPtr hbmColor = CreateDIBSection(IntPtr.Zero, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (hbmColor == IntPtr.Zero)
            return IntPtr.Zero;

        Marshal.Copy(bgra, 0, bits, bgra.Length);

        byte[] maskBytes = new byte[size * 4]; // 1-bpp AND mask (0 = use alpha channel)
        IntPtr hbmMask = CreateBitmap(size, size, 1, 1, maskBytes);
        if (hbmMask == IntPtr.Zero)
        {
            DeleteObject(hbmColor);
            return IntPtr.Zero;
        }

        var iconInfo = new IconInfo
        {
            fIcon = true,
            hbmMask = hbmMask,
            hbmColor = hbmColor,
        };
        IntPtr hIcon = CreateIconIndirect(ref iconInfo);
        DeleteObject(hbmColor);
        DeleteObject(hbmMask);
        return hIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    internal struct ThumbButton
    {
        public uint dwMask;
        public uint iId;
        public uint iBitmap;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szTip;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
