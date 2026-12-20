using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;

namespace ChipForge.Core.Diagnostics;

public sealed record SomProbeMarker(
    int Index,
    double StartSec,
    double EndSec,
    string Label);

/// <summary>
/// Zero-dependency <c>768x384</c> 8-bit RGB PNG encoder and Set-of-Mark (SoM) 3-panel spectrogram
/// strip renderer for Zoom-3 Audio Judge multimodal probes.
/// Uses <see cref="ZLibStream"/> + IEEE CRC-32 with zero external NuGet dependencies.
/// </summary>
public static class AudioJudgePngProbe
{
    public const int Width = 768;
    public const int Height = 384;

    private const int PlotX0 = 54;
    private const int PlotW = 702; // 54 + 702 = 756 (12 px right margin)
    private const int TopY0 = 18;
    private const int TopH = 114;
    private const int MidY0 = 152;
    private const int MidH = 114;
    private const int BotY0 = 286;
    private const int BotH = 74;

    public static void WriteStripPng(
        string outPath,
        string topTitle,
        string midTitle,
        string botTitle,
        float[] topMatrix,
        int topBins,
        float[] midMatrix,
        int midBins,
        int numCols,
        double startSec,
        double endSec,
        IReadOnlyList<float> timelineValues,
        float timelineMin,
        float timelineMax,
        float timelineRefLine,
        bool isLinearMidFreq,
        IReadOnlyList<SomProbeMarker> markers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outPath);
        double spanSec = Math.Max(0.05, endSec - startSec);
        var canvas = new byte[Width * Height * 3];

        // Dark graphite studio background (#0F1115)
        FillRect(canvas, 0, 0, Width, Height, 15, 17, 21);

        // Titles
        DrawText(canvas, PlotX0, 6, topTitle, 203, 213, 225);
        DrawText(canvas, PlotX0, 140, midTitle, 203, 213, 225);
        DrawText(canvas, PlotX0, 274, botTitle, 203, 213, 225);

        // Heatmaps
        DrawHeatmapPanel(canvas, PlotX0, TopY0, PlotW, TopH, topMatrix, numCols, topBins);
        DrawHeatmapPanel(canvas, PlotX0, MidY0, PlotW, MidH, midMatrix, numCols, midBins);

        // Axis labels (frequency)
        DrawText(canvas, 4, TopY0 + 2, "13K", 148, 163, 184);
        DrawText(canvas, 4, TopY0 + TopH / 2 - 3, "1.2K", 148, 163, 184);
        DrawText(canvas, 4, TopY0 + TopH - 9, "50HZ", 148, 163, 184);

        if (isLinearMidFreq)
        {
            DrawText(canvas, 4, MidY0 + 2, "6KHZ", 148, 163, 184);
            DrawText(canvas, 4, MidY0 + MidH / 2 - 3, "3KHZ", 148, 163, 184);
            DrawText(canvas, 4, MidY0 + MidH - 9, "0HZ", 148, 163, 184);
        }
        else
        {
            DrawText(canvas, 4, MidY0 + 2, "13K", 148, 163, 184);
            DrawText(canvas, 4, MidY0 + MidH / 2 - 3, "1.2K", 148, 163, 184);
            DrawText(canvas, 4, MidY0 + MidH - 9, "50HZ", 148, 163, 184);
        }

        // Bottom timeline panel
        FillRect(canvas, PlotX0, BotY0, PlotW, BotH, 20, 24, 31);
        DrawRectBorder(canvas, PlotX0, BotY0, PlotW, BotH, 48, 56, 70);

        float tRange = Math.Max(0.01f, timelineMax - timelineMin);
        var inv = CultureInfo.InvariantCulture;
        DrawText(canvas, 4, BotY0 + 2, timelineMax.ToString("0.0", inv), 148, 163, 184);
        DrawText(canvas, 4, BotY0 + BotH - 9, timelineMin.ToString("0.0", inv), 148, 163, 184);

        // Reference line
        int refY = BotY0 + BotH - 1 - (int)Math.Clamp(((timelineRefLine - timelineMin) / tRange) * (BotH - 2), 0, BotH - 2);
        for (int x = PlotX0 + 1; x < PlotX0 + PlotW - 1; x += 4)
        {
            SetPixel(canvas, x, refY, 245, 158, 11);
            SetPixel(canvas, x + 1, refY, 245, 158, 11);
        }

        // Timeline curve (Phosphor-Cyan #22D3EE)
        if (timelineValues.Count >= 2)
        {
            int prevX = PlotX0;
            int prevY = BotY0 + BotH - 1 - (int)Math.Clamp(((timelineValues[0] - timelineMin) / tRange) * (BotH - 4), 1, BotH - 3);
            for (int i = 1; i < timelineValues.Count; i++)
            {
                int x = PlotX0 + (int)Math.Round(i * (PlotW - 1.0) / (timelineValues.Count - 1.0));
                int y = BotY0 + BotH - 1 - (int)Math.Clamp(((timelineValues[i] - timelineMin) / tRange) * (BotH - 4), 1, BotH - 3);
                DrawLine(canvas, prevX, prevY, x, y, 34, 211, 238);
                prevX = x;
                prevY = y;
            }
        }

        // Vertical time grid ticks (0.25 s or 0.5 s)
        double step = spanSec <= 2.5 ? 0.25 : 0.5;
        double firstTick = Math.Ceiling(startSec / step) * step;
        for (double t = firstTick; t <= endSec + 1e-6; t += step)
        {
            int x = PlotX0 + (int)Math.Round(((t - startSec) / spanSec) * (PlotW - 1));
            if (x < PlotX0 || x >= PlotX0 + PlotW) continue;
            DrawDashedVLine(canvas, x, TopY0, TopY0 + TopH - 1, 70, 82, 102);
            DrawDashedVLine(canvas, x, MidY0, MidY0 + MidH - 1, 70, 82, 102);
            DrawDashedVLine(canvas, x, BotY0, BotY0 + BotH - 1, 55, 65, 81);
            string ts = $"{t.ToString("0.00", inv)}S";
            int tx = Math.Clamp(x - ts.Length * 3, 2, Width - ts.Length * 6 - 2);
            DrawText(canvas, tx, 368, ts, 148, 163, 184);
        }

        // Set-of-Mark bounding boxes [1], [2], ...
        foreach (var m in markers)
        {
            double c0 = Math.Clamp(m.StartSec, startSec, endSec);
            double c1 = Math.Clamp(m.EndSec, startSec, endSec);
            if (c1 <= c0) continue;
            int x0 = PlotX0 + (int)Math.Round(((c0 - startSec) / spanSec) * (PlotW - 1));
            int x1 = PlotX0 + (int)Math.Round(((c1 - startSec) / spanSec) * (PlotW - 1));
            if (x1 - x0 < 6) x1 = Math.Min(PlotX0 + PlotW - 1, x0 + 6);

            DrawRectBorder(canvas, x0, BotY0 + 2, x1 - x0 + 1, BotH - 4, 245, 158, 11);
            DrawRectBorder(canvas, x0, MidY0 + 1, x1 - x0 + 1, MidH - 2, 245, 158, 11);

            string badge = $"[{m.Index}]";
            int bw = badge.Length * 6 + 4;
            int bx = Math.Clamp(x0, PlotX0, PlotX0 + PlotW - bw);
            FillRect(canvas, bx, BotY0 + 3, bw, 11, 245, 158, 11);
            DrawText(canvas, bx + 2, BotY0 + 5, badge, 15, 17, 21);
        }

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        WriteRgbPng(outPath, Width, Height, canvas);
    }

    private static void DrawHeatmapPanel(
        byte[] canvas,
        int x0,
        int y0,
        int w,
        int h,
        float[] matrix,
        int cols,
        int bins)
    {
        FillRect(canvas, x0, y0, w, h, 20, 24, 31);
        if (cols > 0 && bins > 0 && matrix.Length >= cols * bins)
        {
            float maxVal = 1e-4f;
            for (int i = 0; i < cols * bins; i++)
            {
                if (matrix[i] > maxVal) maxVal = matrix[i];
            }

            for (int px = 0; px < w; px++)
            {
                int col = Math.Clamp((int)((px / (double)Math.Max(1, w - 1)) * (cols - 1)), 0, cols - 1);
                int rowOff = col * bins;
                for (int py = 0; py < h; py++)
                {
                    double frac = 1.0 - (py / (double)Math.Max(1, h - 1));
                    int bin = Math.Clamp((int)(frac * (bins - 1)), 0, bins - 1);
                    float raw = matrix[rowOff + bin] / maxVal;
                    float t = Math.Clamp(MathF.Pow(Math.Max(0f, raw), 0.42f), 0f, 1f);
                    var (r, g, b) = MapVfdHeat(t);
                    SetPixel(canvas, x0 + px, y0 + py, r, g, b);
                }
            }
        }
        DrawRectBorder(canvas, x0, y0, w, h, 48, 56, 70);
    }

    private static (byte R, byte G, byte B) MapVfdHeat(float t)
    {
        if (t < 0.25f)
        {
            float u = t / 0.25f;
            return ((byte)(15 + u * 8), (byte)(19 + u * 28), (byte)(28 + u * 54));
        }
        if (t < 0.55f)
        {
            float u = (t - 0.25f) / 0.30f;
            return ((byte)(23 + u * 11), (byte)(47 + u * 145), (byte)(82 + u * 135));
        }
        if (t < 0.82f)
        {
            float u = (t - 0.55f) / 0.27f;
            return ((byte)(34 + u * 211), (byte)(192 - u * 34), (byte)(217 - u * 206));
        }
        {
            float u = (t - 0.82f) / 0.18f;
            return ((byte)(245 + u * 10), (byte)(158 + u * 90), (byte)(11 + u * 224));
        }
    }

    private static void SetPixel(byte[] canvas, int x, int y, byte r, byte g, byte b)
    {
        if ((uint)x >= Width || (uint)y >= Height) return;
        int idx = (y * Width + x) * 3;
        canvas[idx] = r;
        canvas[idx + 1] = g;
        canvas[idx + 2] = b;
    }

    private static void FillRect(byte[] canvas, int x0, int y0, int w, int h, byte r, byte g, byte b)
    {
        int x1 = Math.Min(Width, x0 + w);
        int y1 = Math.Min(Height, y0 + h);
        for (int y = Math.Max(0, y0); y < y1; y++)
        {
            int row = y * Width * 3;
            for (int x = Math.Max(0, x0); x < x1; x++)
            {
                int i = row + x * 3;
                canvas[i] = r;
                canvas[i + 1] = g;
                canvas[i + 2] = b;
            }
        }
    }

    private static void DrawRectBorder(byte[] canvas, int x0, int y0, int w, int h, byte r, byte g, byte b)
    {
        int x1 = x0 + w - 1;
        int y1 = y0 + h - 1;
        for (int x = x0; x <= x1; x++)
        {
            SetPixel(canvas, x, y0, r, g, b);
            SetPixel(canvas, x, y1, r, g, b);
        }
        for (int y = y0; y <= y1; y++)
        {
            SetPixel(canvas, x0, y, r, g, b);
            SetPixel(canvas, x1, y, r, g, b);
        }
    }

    private static void DrawDashedVLine(byte[] canvas, int x, int y0, int y1, byte r, byte g, byte b)
    {
        for (int y = y0; y <= y1; y += 4)
        {
            SetPixel(canvas, x, y, r, g, b);
            if (y + 1 <= y1) SetPixel(canvas, x, y + 1, r, g, b);
        }
    }

    private static void DrawLine(byte[] canvas, int x0, int y0, int x1, int y1, byte r, byte g, byte b)
    {
        int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
        int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
        int err = dx + dy;
        while (true)
        {
            SetPixel(canvas, x0, y0, r, g, b);
            SetPixel(canvas, x0, y0 + 1, r, g, b);
            if (x0 == x1 && y0 == y1) break;
            int e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
    }

    private static void DrawText(byte[] canvas, int x, int y, string text, byte r, byte g, byte b)
    {
        int cx = x;
        foreach (char raw in text)
        {
            char ch = char.ToUpperInvariant(raw);
            if (Font5x7.TryGetValue(ch, out byte[]? glyph))
            {
                for (int gy = 0; gy < 7; gy++)
                {
                    byte bits = glyph[gy];
                    for (int gx = 0; gx < 5; gx++)
                    {
                        if ((bits & (1 << (4 - gx))) != 0)
                            SetPixel(canvas, cx + gx, y + gy, r, g, b);
                    }
                }
            }
            cx += 6;
        }
    }

    private static void WriteRgbPng(string path, int width, int height, byte[] rgb)
    {
        byte[] raw = new byte[height * (1 + width * 3)];
        int stride = width * 3;
        for (int y = 0; y < height; y++)
        {
            int dst = y * (1 + stride);
            raw[dst] = 0; // filter None
            Buffer.BlockCopy(rgb, y * stride, raw, dst + 1, stride);
        }

        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(raw, 0, raw.Length);
            idat = ms.ToArray();
        }

        using var fs = File.Create(path);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        ihdr[10] = 0; // deflate
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // non-interlaced
        WriteChunk(fs, "IHDR"u8, ihdr);
        WriteChunk(fs, "IDAT"u8, idat);
        WriteChunk(fs, "IEND"u8, []);
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type4, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);
        s.Write(type4);
        s.Write(data);
        uint crc = ComputeCrc32(type4, data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        s.Write(lenBuf);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
            t[n] = c;
        }
        return t;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type4, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in type4)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static readonly Dictionary<char, byte[]> Font5x7 = new()
    {
        ['0'] = [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
        ['1'] = [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
        ['2'] = [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F],
        ['3'] = [0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E],
        ['4'] = [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
        ['5'] = [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
        ['6'] = [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E],
        ['7'] = [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
        ['8'] = [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
        ['9'] = [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
        ['A'] = [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
        ['B'] = [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
        ['C'] = [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E],
        ['D'] = [0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C],
        ['E'] = [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
        ['F'] = [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
        ['G'] = [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F],
        ['H'] = [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
        ['I'] = [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E],
        ['J'] = [0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C],
        ['K'] = [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
        ['L'] = [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
        ['M'] = [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
        ['N'] = [0x11, 0x11, 0x19, 0x15, 0x13, 0x11, 0x11],
        ['O'] = [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
        ['P'] = [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
        ['Q'] = [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D],
        ['R'] = [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
        ['S'] = [0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E],
        ['T'] = [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
        ['U'] = [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
        ['V'] = [0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04],
        ['W'] = [0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11],
        ['X'] = [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
        ['Y'] = [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
        ['Z'] = [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
        ['.'] = [0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C],
        [','] = [0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08],
        [':'] = [0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x0C, 0x00],
        ['-'] = [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
        ['+'] = [0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00],
        ['/'] = [0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10],
        ['('] = [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
        [')'] = [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08],
        ['['] = [0x0E, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0E],
        [']'] = [0x0E, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0E],
        ['%'] = [0x19, 0x19, 0x02, 0x04, 0x08, 0x13, 0x13],
        ['='] = [0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00],
        ['$'] = [0x04, 0x0F, 0x14, 0x0E, 0x05, 0x1E, 0x04],
        [' '] = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
    };
}
