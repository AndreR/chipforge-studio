using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace ChipForge.Core;

public static partial class MidiParser
{
    public static (string? OrigAuthor, string? OrigCopyright, string? OrigYear) ExtractMidiMetadataFromFile(string path)
    {
        string? origAuthor = null;
        string? origCr = null;
        string? origYear = null;

        byte[] data = File.ReadAllBytes(path);
        if (data.Length >= 14 && data[0] == (byte)'M' && data[1] == (byte)'T' && data[2] == (byte)'h' && data[3] == (byte)'d')
        {
            ReadOnlySpan<byte> span = data;
            uint hdrLen = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4));
            if (hdrLen < 6)
                return (origAuthor, origCr, origYear);

            int pos = 8 + (int)hdrLen;
            var texts = new List<string>();
            var trackNames = new List<string>();
            var crList = new List<string>();

            while (pos + 8 <= data.Length)
            {
                bool isMTrk = data[pos] == (byte)'M' && data[pos + 1] == (byte)'T' && data[pos + 2] == (byte)'r' && data[pos + 3] == (byte)'k';
                pos += 4;
                uint length = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(pos, 4));
                pos += 4;
                int end = (int)Math.Min((long)data.Length, pos + (long)length);
                if (!isMTrk)
                {
                    pos = end;
                    continue;
                }

                int tpos = pos;
                int runningSt = 0;
                while (tpos < end)
                {
                    while (tpos < end)
                    {
                        byte b = data[tpos++];
                        if ((b & 0x80) == 0) break;
                    }
                    if (tpos >= end) break;
                    int st = data[tpos];
                    if (st >= 0x80)
                    {
                        tpos++;
                        if (st < 0xF0)
                            runningSt = st;
                        else if (st < 0xF8)
                            runningSt = 0;
                    }
                    else
                    {
                        if (runningSt == 0)
                        {
                            tpos++;
                            continue;
                        }
                        st = runningSt;
                    }

                    if (st == 0xFF)
                    {
                        if (tpos >= end) break;
                        byte mt = data[tpos++];
                        int ml = 0;
                        while (tpos < end)
                        {
                            byte b = data[tpos++];
                            ml = (ml << 7) | (b & 0x7F);
                            if ((b & 0x80) == 0) break;
                        }
                        int sliceLen = Math.Max(0, Math.Min(end, tpos + ml) - tpos);
                        string txt = Encoding.Latin1.GetString(data, tpos, sliceLen).Trim();
                        tpos += ml;
                        if (txt.Length > 0)
                        {
                            if (mt == 0x02) crList.Add(txt);
                            else if (mt == 0x01) texts.Add(txt);
                            else if (mt == 0x03) trackNames.Add(txt);
                        }
                    }
                    else if (st == 0xF0 || st == 0xF7)
                    {
                        int ml = 0;
                        while (tpos < end)
                        {
                            byte b = data[tpos++];
                            ml = (ml << 7) | (b & 0x7F);
                            if ((b & 0x80) == 0) break;
                        }
                        tpos += ml;
                    }
                    else if (st >= 0xF1 && st <= 0xF6)
                    {
                        tpos += (st == 0xF1 || st == 0xF3) ? 1 : (st == 0xF2 ? 2 : 0);
                    }
                    else if (st >= 0xF8)
                    {
                        // 0 bytes
                    }
                    else
                    {
                        int cmd = st & 0xF0;
                        tpos += (cmd == 0xC0 || cmd == 0xD0) ? 1 : 2;
                    }
                }
                pos = end;
            }

            foreach (string cr in crList)
            {
                string lowerCr = cr.ToLowerInvariant();
                if (lowerCr.Contains("<song author", StringComparison.Ordinal) ||
                    lowerCr.Contains("noteworthy", StringComparison.Ordinal))
                    continue;

                var mYr = YearRegex().Match(cr);
                if (mYr.Success && origYear is null)
                    origYear = mYr.Groups[1].Value;

                string crClean = CopyrightCleanRegex().Replace(cr, "").Trim(' ', ',', ':', '.', '-', '_');
                if (crClean.Length > 2 && origCr is null)
                    origCr = crClean.Split('\n')[0].Trim();
            }

            foreach (string t in texts.Concat(trackNames.Take(2)))
            {
                if (origAuthor is null)
                {
                    var mBy = ComposedByRegex().Match(t);
                    if (mBy.Success)
                    {
                        string cand = mBy.Groups[1].Value.Split(['\r', '\n'], StringSplitOptions.None)[0].Trim();
                        string candLow = cand.ToLowerInvariant();
                        if (cand.Length > 0 && !ContainsAny(candLow, "unregistered", "noteworthy", "converted", "unknown", "rcpconv", "xmi2mid", "software", "exe"))
                            origAuthor = cand;
                    }
                }
                var mYr = YearRegex().Match(t);
                if (mYr.Success && origYear is null)
                    origYear = mYr.Groups[1].Value;
            }
        }

        return (origAuthor, origCr, origYear);
    }

    /// <summary>Maximum length of the author / copyright fields of a GoatTracker song header.</summary>
    private const int SongHeaderFieldMaxChars = 31;

    /// <summary>
    /// Author and copyright for the song header, taken exclusively from the MIDI file's own metadata
    /// (copyright text, composer / "composed by" meta text, year). Nothing is derived from the file name and no
    /// arranger is injected; missing information stays empty.
    /// </summary>
    public static (string Author, string Copyright) ExtractMidiAuthorship(string midiPath)
    {
        string? metaAuthor = null;
        string? metaCr = null;
        string? metaYear = null;
        if (File.Exists(midiPath))
        {
            try
            {
                (metaAuthor, metaCr, metaYear) = ExtractMidiMetadataFromFile(midiPath);
            }
            catch (Exception)
            {
                // Metadata is optional: any parse failure leaves the song header author / copyright empty
                // (the notes themselves are parsed, and validated, separately by ParseMidiFull).
            }
        }

        string author = Truncate(metaAuthor, SongHeaderFieldMaxChars);

        string origCr = !string.IsNullOrEmpty(metaCr)
            ? (metaYear is not null ? $"{metaYear} " : "") + metaCr
            : metaYear ?? string.Empty;
        string copyright = Truncate(origCr, SongHeaderFieldMaxChars);

        return (author, copyright);
    }

    private static string Truncate(string? text, int maxChars)
    {
        string t = (text ?? string.Empty).Trim();
        return t.Length > maxChars ? t[..maxChars].TrimEnd() : t;
    }

    [GeneratedRegex(@"\b(19\d\d|20\d\d)\b")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"©|\(c\)|copyright|all rights reserved|\b\d{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyrightCleanRegex();

    [GeneratedRegex(@"\b(?:by|composed by|composer:)\s+([A-Za-z0-9_\-\.\s&]{3,25})", RegexOptions.IgnoreCase)]
    private static partial Regex ComposedByRegex();
}
