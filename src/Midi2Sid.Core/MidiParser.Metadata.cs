using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Midi2Sid.Core;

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

    public static (string Author, string Copyright) ExtractMidiAuthorship(string midiPath)
    {
        string fname = Path.GetFileName(midiPath);
        string lowName = fname.ToLowerInvariant();

        string? metaAuthor = null;
        string? metaCr = null;
        string? metaYear = null;
        if (File.Exists(midiPath))
        {
            try
            {
                (metaAuthor, metaCr, metaYear) = ExtractMidiMetadataFromFile(midiPath);
            }
            catch
            {
                // Ignore metadata parse errors
            }
        }

        string? origAuthor = null;
        string? origCr = null;

        if (ContainsAny(lowName, "country manor", "cavalry", "in the begin", "fight 2", "daydream", "anno 1602", "pitzer"))
        {
            origAuthor = "Markus Pitzer";
            origCr = "1998 Sunflowers";
        }
        else if (ContainsAny(lowName, "som_maintheme", "som_pureland", "som_underworld", "secret of mana", "one_of_them_is_hope"))
        {
            origAuthor = "Hiroki Kikuta";
            origCr = "1993 Square";
        }
        else if (lowName.Contains("settlers", StringComparison.Ordinal) || SettlersRegex().IsMatch(lowName))
        {
            origAuthor = "Haiko Ruttmann";
            origCr = "1996 BlueByte";
        }
        else if (ContainsAny(lowName, "dhalsim", "honda", "street_fighter", "sf2"))
        {
            origAuthor = "Yoko Shimomura";
            origCr = "1991 Capcom";
        }
        else if (lowName.Contains("arcadelt", StringComparison.Ordinal))
        {
            origAuthor = "Jacob Arcadelt";
        }
        else if (lowName.Contains("bruckner", StringComparison.Ordinal))
        {
            origAuthor = "Anton Bruckner";
        }
        else if (lowName.Contains("wolkenstein", StringComparison.Ordinal))
        {
            origAuthor = "O. v. Wolkenstein";
        }
        else if (lowName.Contains("machaut", StringComparison.Ordinal))
        {
            origAuthor = "G. de Machaut";
        }
        else if (lowName.Contains("philippe-de-vitry", StringComparison.Ordinal) || lowName.Contains("vitry", StringComparison.Ordinal))
        {
            origAuthor = "Philippe de Vitry";
        }
        else if (lowName.Contains("isaac", StringComparison.Ordinal))
        {
            origAuthor = "Heinrich Isaac";
            origCr = "Curtis Clark";
        }
        else if (ContainsAny(lowName, "quite noble festivities", "suess") || SssRegex().IsMatch(lowName))
        {
            origAuthor = "Y.Süss & R.Birner";
        }
        else if (ContainsAny(lowName, "rule the world", "glante", "glnte"))
        {
            origAuthor = "Håkan Glänte";
        }
        else if (ContainsAny(lowName, "palaestinalied", "walther"))
        {
            origAuthor = "W. v. d. Vogelweide";
        }
        else if (ContainsAny(lowName, "cantiga", "alfonso") || CantigaRegex().IsMatch(lowName))
        {
            origAuthor = "Alfonso X";
        }
        else
        {
            if (!string.IsNullOrEmpty(metaAuthor))
                origAuthor = metaAuthor;
            if (!string.IsNullOrEmpty(metaCr))
                origCr = (metaYear is not null ? $"{metaYear} " : "") + metaCr;
            else if (!string.IsNullOrEmpty(metaYear))
                origCr = metaYear;
        }

        if (string.IsNullOrEmpty(origAuthor))
        {
            var mArr = ArrangedByRegex().Match(fname);
            if (mArr.Success)
            {
                origAuthor = mArr.Groups[1].Value.Trim();
            }
            else if (fname.Contains(" - ", StringComparison.Ordinal))
            {
                string prefix = fname.Split(" - ", 2)[0].Trim();
                if (prefix.Length is >= 3 and <= 20 &&
                    !DigitsOnlyRegex().IsMatch(prefix) &&
                    !ContainsAny(prefix.ToLowerInvariant(), "anno", "c64", "track"))
                {
                    origAuthor = prefix;
                }
            }
        }

        const string arrSuffix = " / Arr. A. Reichelt";
        const string arrSuffixShort = " / Arr. A.Reichelt";

        string author;
        if (!string.IsNullOrEmpty(origAuthor))
        {
            string full = $"{origAuthor}{arrSuffix}";
            if (full.Length <= 31)
            {
                author = full;
            }
            else
            {
                string full2 = $"{origAuthor}{arrSuffixShort}";
                if (full2.Length <= 31)
                {
                    author = full2;
                }
                else
                {
                    string[] parts = origAuthor.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        string shortOrig = $"{parts[0][0]}. {string.Join(" ", parts.Skip(1))}";
                        string full3 = $"{shortOrig}{arrSuffixShort}";
                        author = full3.Length <= 31 ? full3 : full3[..31];
                    }
                    else
                    {
                        author = full2[..31];
                    }
                }
            }
        }
        else
        {
            author = "Andre Reichelt";
        }

        string copyrightStr;
        if (!string.IsNullOrEmpty(origCr))
        {
            string[] words = origCr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string cTag;
            if (words.Length >= 2 && words[0].All(char.IsAsciiDigit))
            {
                string compName = words[1].Length > 6 ? words[1][..6] : words[1];
                cTag = $"{words[0]} {compName}" + (words[1].Length > 6 ? "." : "");
            }
            else
            {
                cTag = (origCr.Length > 12 ? origCr[..12] : origCr).Trim();
            }
            string fullCr = $"{cTag} / 2026 Kontor 1364";
            if (fullCr.Length <= 31)
            {
                copyrightStr = fullCr;
            }
            else
            {
                string shortTag = cTag.Length > 6 ? cTag[..6] : cTag;
                string fallbackCr = $"{shortTag} / 2026 Kontor";
                copyrightStr = fallbackCr.Length > 31 ? fallbackCr[..31] : fallbackCr;
            }
        }
        else
        {
            copyrightStr = "2026 Kontor 1364";
        }

        return (author, copyrightStr);
    }

    [GeneratedRegex(@"\b(19\d\d|20\d\d)\b")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"©|\(c\)|copyright|all rights reserved|\b\d{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyrightCleanRegex();

    [GeneratedRegex(@"\b(?:by|composed by|composer:)\s+([A-Za-z0-9_\-\.\s&]{3,25})", RegexOptions.IgnoreCase)]
    private static partial Regex ComposedByRegex();

    [GeneratedRegex(@"(?:^|[^a-z0-9])(?:01-intro|02-settlers|03-settlers|04-settlers|05-settlers)(?:[^a-z0-9]|$)")]
    private static partial Regex SettlersRegex();

    [GeneratedRegex(@"(?:^|[^a-z0-9])sss(?:[^a-z0-9]|$)")]
    private static partial Regex SssRegex();

    [GeneratedRegex(@"(?:^|[^a-z0-9])c(?:10|42|77|100|119|129|166|193|215|332|353|384)(?:[^a-z0-9]|$)")]
    private static partial Regex CantigaRegex();

    [GeneratedRegex(@"arranged by\s+([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ArrangedByRegex();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnlyRegex();
}
