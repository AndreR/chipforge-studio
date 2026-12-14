using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ChipForge.Core;

/// <summary>
/// Hardware-grounded Multi-SID (1..3 MOS 6581/8580 chips, 3..9 voices) support.
/// </summary>
public static class DualSid
{
    public const int VoicesPerSid = 3;
    public const int MaxSids = 3;
    public const int DefaultSid2Address = 0xD420;
    public const int DefaultSid3Address = 0xD440;

    /// <summary>Return physical SID chip index (0 for Ch 0..2, 1 for Ch 3..5, 2 for Ch 6..8).</summary>
    public static int SidChipOf(int ch) => MusicMath.FloorDiv(ch, VoicesPerSid);

    /// <summary>Return chip-local voice index 0..2 for channel <paramref name="ch"/>.</summary>
    public static int LocalVoiceOf(int ch) => MusicMath.Mod(ch, VoicesPerSid);

    /// <summary>Return the 3 channel indices belonging to physical SID chip <paramref name="chipIdx"/>.</summary>
    public static (int Ch0, int Ch1, int Ch2) ChipChannels(int chipIdx)
    {
        int baseCh = chipIdx * VoicesPerSid;
        return (baseCh, baseCh + 1, baseCh + 2);
    }

    /// <summary>
    /// Return the physical MOS 6581/8580 Ring Modulation source voice for channel <paramref name="ch"/>.
    /// Strictly chip-local: Voice 0 &lt;- Voice 2, Voice 1 &lt;- Voice 0, Voice 2 &lt;- Voice 1 on the SAME chip.
    /// </summary>
    public static int RingmodModulatorOf(int ch)
    {
        int chip = SidChipOf(ch);
        int localV = LocalVoiceOf(ch);
        return chip * VoicesPerSid + MusicMath.Mod(localV - 1, VoicesPerSid);
    }

    /// <summary>Return the third (non-modulator) voice on the SAME physical SID chip as <paramref name="ch"/>.</summary>
    public static int RingmodOtherVoiceOf(int ch)
    {
        int chip = SidChipOf(ch);
        int localV = LocalVoiceOf(ch);
        return chip * VoicesPerSid + MusicMath.Mod(localV + 1, VoicesPerSid);
    }

    /// <summary>
    /// Encode a C64 I/O SID base address into the PSID v3/v4 header byte (offset 0x7A / 0x7B).
    /// Valid ranges are $D420-$D7E0 and $DE00-$DFE0, 0x20-aligned. Example: 0xD420 -&gt; 0x42.
    /// </summary>
    public static byte EncodePsidSidAddr(int addr)
    {
        bool validRange = (addr >= 0xD420 && addr <= 0xD7E0) || (addr >= 0xDE00 && addr <= 0xDFE0);
        if (!validRange || (addr & 0x1F) != 0)
        {
            throw new ArgumentException(
                $"Invalid PSID v3 secondSIDAddress 0x{addr:X4}: must be 0x20-aligned in $D420-$D7E0 or $DE00-$DFE0",
                nameof(addr));
        }
        return (byte)((addr >> 4) & 0xFF);
    }

    /// <summary>Locate GTUltra's multi-SID <c>gt2reloc</c> relocator binary via GTULTRA_RELOC or PATH.</summary>
    public static string? FindGtUltraReloc()
    {
        string? envP = Environment.GetEnvironmentVariable("GTULTRA_RELOC");
        if (!string.IsNullOrEmpty(envP) && File.Exists(envP))
            return envP;

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        char sep = OperatingSystem.IsWindows() ? ';' : ':';
        string exeName = OperatingSystem.IsWindows() ? "gt2reloc.exe" : "gt2reloc";
        foreach (string dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            string cand = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(cand))
                return cand;
        }
        return null;
    }

    /// <summary>Normalize text to ASCII safe for GTS5 / PSID 32-byte metadata fields.</summary>
    public static byte[] Gt2Ascii(string? text)
    {
        string s = text ?? string.Empty;
        var mapped = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            switch (ch)
            {
                case 'ä': mapped.Append("ae"); break;
                case 'ö': mapped.Append("oe"); break;
                case 'ü': mapped.Append("ue"); break;
                case 'Ä': mapped.Append("Ae"); break;
                case 'Ö': mapped.Append("Oe"); break;
                case 'Ü': mapped.Append("Ue"); break;
                case 'ß': mapped.Append("ss"); break;
                case 'å': mapped.Append('a'); break;
                case 'Å': mapped.Append('A'); break;
                default: mapped.Append(ch); break;
            }
        }

        string normalized = mapped.ToString().Normalize(NormalizationForm.FormKD);
        var stripped = new StringBuilder(normalized.Length);
        foreach (char ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                stripped.Append(ch);
        }

        var asciiEncoder = Encoding.GetEncoding(
            "us-ascii",
            new EncoderReplacementFallback("?"),
            new DecoderReplacementFallback("?"));
        return asciiEncoder.GetBytes(stripped.ToString());
    }

    private static void WriteFixedPaddedAscii(List<byte> dst, string? text, int maxContentLen, int totalLen)
    {
        byte[] raw = Gt2Ascii(text);
        int copyLen = Math.Min(raw.Length, maxContentLen);
        for (int i = 0; i < copyLen; i++)
            dst.Add(raw[i]);
        for (int i = copyLen; i < totalLen; i++)
            dst.Add(0x00);
    }

    /// <summary>
    /// Resolve per-chip MOS SID chip models ("6581" or "8580") for 1..3 chips.
    /// </summary>
    public static string[] ResolveSidModels(string? sidModel = "8580", int numSids = 1, IEnumerable<string>? sidModels = null)
    {
        int n = MusicMath.Clamp(numSids, 1, MaxSids);
        string @base = string.IsNullOrWhiteSpace(sidModel) ? "8580" : sidModel.Trim();
        if (@base is not ("6581" or "8580"))
            throw new ArgumentException($"Unsupported SID model '{@base}' (expected '6581' or '8580').", nameof(sidModel));

        List<string> parts = [];
        if (sidModels is not null)
        {
            foreach (string raw in sidModels)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                foreach (string sub in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!string.IsNullOrEmpty(sub))
                        parts.Add(sub);
                }
            }
        }

        if (parts.Count == 0)
        {
            var res = new string[n];
            Array.Fill(res, @base);
            return res;
        }

        foreach (string p in parts)
        {
            if (p is not ("6581" or "8580"))
                throw new ArgumentException($"Unsupported per-chip SID model '{p}' (expected '6581' or '8580').", nameof(sidModels));
        }

        while (parts.Count < n)
            parts.Add(parts[^1]);

        return parts.Take(n).ToArray();
    }

    /// <summary>
    /// Serialize instruments, patterns, orderlists, and tables into a valid GTS5 <c>.sng</c> byte buffer.
    /// - <paramref name="numSids"/> == 1: standard 3-channel GoatTracker 2 GTS5 binary.
    /// - <paramref name="numSids"/> &gt;= 2: 6- or 9-channel GTUltra GTS5 binary with GTUltra editor metadata footer.
    /// </summary>
    public static byte[] SerializeSng(
        string? songTitle,
        string? author,
        string? copyrightStr,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns,
        IReadOnlyList<byte[]> chOrders,
        SongTables tables,
        int numSids = 1,
        string sidModel = "8580",
        int multispeed = 1,
        bool isNtsc = false)
    {
        return SerializeMultiSubtuneSng(
            songTitle, author, copyrightStr,
            instruments, patterns, [chOrders], tables,
            numSids, sidModel, multispeed, isNtsc);
    }

    /// <summary>
    /// Serialize a single- or multi-subtune GTS5 <c>.sng</c> with shared instruments, tables, and pattern pool (1-SID, 2-SID, or paired 3-SID).
    /// </summary>
    public static byte[] SerializeMultiSubtuneSng(
        string? songTitle,
        string? author,
        string? copyrightStr,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns,
        IReadOnlyList<IReadOnlyList<byte[]>> subtuneOrders,
        SongTables tables,
        int numSids = 1,
        string sidModel = "8580",
        int multispeed = 1,
        bool isNtsc = false)
    {
        if (numSids < 1 || numSids > MaxSids)
            throw new ArgumentOutOfRangeException(nameof(numSids), $"num_sids must be in 1..{MaxSids}, got {numSids}");
        if (subtuneOrders.Count == 0)
            throw new ArgumentException("Expected at least 1 subtune orderlist set.", nameof(subtuneOrders));

        int maxLogicalSubtunes = numSids == 3 ? Gt2Constants.MaxSubtunes / 2 : Gt2Constants.MaxSubtunes;
        if (subtuneOrders.Count > maxLogicalSubtunes)
        {
            throw new ArgumentException(
                $"GTS5 subtune count {subtuneOrders.Count} exceeds limit {maxLogicalSubtunes} for {numSids}-SID export",
                nameof(subtuneOrders));
        }

        int numCh = numSids * VoicesPerSid;
        for (int subI = 0; subI < subtuneOrders.Count; subI++)
        {
            var subOrd = subtuneOrders[subI];
            if (subOrd.Count != numCh)
                throw new ArgumentException($"Subtune {subI}: expected {numCh} channel orderlists for {numSids} SID(s), got {subOrd.Count}", nameof(subtuneOrders));
            for (int chI = 0; chI < numCh; chI++)
            {
                if (subOrd[chI].Length < 1 || subOrd[chI].Length > 256)
                    throw new ArgumentException($"Subtune {subI} channel {chI} orderlist length {subOrd[chI].Length} exceeds limit 256", nameof(subtuneOrders));
            }
        }

        var tablePairs = ValidateSngAssets(instruments, patterns, tables);
        var sng = StartSngHeader(songTitle, author, copyrightStr);
        var patsToWrite = new List<IReadOnlyList<TrackerRow>>(patterns);

        if (numSids == 3)
        {
            int emptyPid = FindOrAppendEmptyPattern(patsToWrite);
            byte[] dummyOrd = [(byte)emptyPid, 0xFF, 0x00];
            sng.Add((byte)(subtuneOrders.Count * 2)); // 2 paired 6-ch subtunes per 9-ch subtune in GTUltra
            foreach (var subOrd in subtuneOrders)
            {
                for (int ch = 0; ch < 6; ch++)
                {
                    sng.Add((byte)(subOrd[ch].Length - 1));
                    sng.AddRange(subOrd[ch]);
                }
                for (int ch = 6; ch < 9; ch++)
                {
                    sng.Add((byte)(subOrd[ch].Length - 1));
                    sng.AddRange(subOrd[ch]);
                }
                for (int d = 0; d < 3; d++)
                {
                    sng.Add((byte)(dummyOrd.Length - 1));
                    sng.AddRange(dummyOrd);
                }
            }
        }
        else
        {
            sng.Add((byte)subtuneOrders.Count);
            foreach (var subOrd in subtuneOrders)
            {
                for (int ch = 0; ch < numCh; ch++)
                {
                    sng.Add((byte)(subOrd[ch].Length - 1));
                    sng.AddRange(subOrd[ch]);
                }
            }
        }

        WriteSngBodyAfterOrders(sng, instruments, patsToWrite, tablePairs, numSids, numCh, sidModel, multispeed, isNtsc);
        return [.. sng];
    }

    internal static bool IsPatternEmpty(IReadOnlyList<TrackerRow> pattern)
    {
        for (int i = 0; i < pattern.Count; i++)
        {
            var r = pattern[i];
            if (r.Note != Gt2Constants.NoteRest || r.Inst != 0 || r.Cmd != 0 || r.Data != 0)
                return false;
        }
        return true;
    }

    private static int FindOrAppendEmptyPattern(List<IReadOnlyList<TrackerRow>> patsToWrite)
    {
        for (int i = 0; i < patsToWrite.Count; i++)
        {
            if (IsPatternEmpty(patsToWrite[i]))
                return i;
        }

        if (patsToWrite.Count >= Gt2Constants.MaxPatterns)
        {
            throw new ArgumentException(
                $"GTS5 3-SID pattern count {patsToWrite.Count} leaves no free slot (max {Gt2Constants.MaxPatterns}) for GTUltra dummy channels",
                "patterns");
        }

        var emptyPat = new TrackerRow[16];
        Array.Fill(emptyPat, TrackerRow.Empty);
        patsToWrite.Add(emptyPat);
        return patsToWrite.Count - 1;
    }

    private static (string Name, List<byte> L, List<byte> R)[] ValidateSngAssets(
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns,
        SongTables tables)
    {
        if (instruments.Count > 63)
            throw new ArgumentException($"GTS5 instrument count {instruments.Count} exceeds limit 63", nameof(instruments));
        if (patterns.Count > 208)
            throw new ArgumentException($"GTS5 pattern count {patterns.Count} exceeds limit 208", nameof(patterns));

        for (int pid = 0; pid < patterns.Count; pid++)
        {
            if (patterns[pid].Count < 1 || patterns[pid].Count > 128)
                throw new ArgumentException($"GTS5 pattern {pid} length {patterns[pid].Count} outside valid 1..128 rows", nameof(patterns));
        }

        (string Name, List<byte> L, List<byte> R)[] tablePairs =
        [
            ("WTBL", tables.WtL, tables.WtR),
            ("PTBL", tables.PtL, tables.PtR),
            ("FTBL", tables.FtL, tables.FtR),
            ("STBL", tables.StL, tables.StR),
        ];
        foreach (var (tblName, lefts, rights) in tablePairs)
        {
            if (lefts.Count > 255 || rights.Count > 255)
                throw new ArgumentException($"GTS5 {tblName} length ({lefts.Count}/{rights.Count}) exceeds limit 255", nameof(tables));
        }

        return tablePairs;
    }

    private static List<byte> StartSngHeader(string? songTitle, string? author, string? copyrightStr)
    {
        var sng = new List<byte>(4096);
        sng.AddRange("GTS5"u8);
        WriteFixedPaddedAscii(sng, songTitle, 31, 32);
        WriteFixedPaddedAscii(sng, author, 31, 32);
        WriteFixedPaddedAscii(sng, copyrightStr, 31, 32);
        return sng;
    }

    private static void WriteSngBodyAfterOrders(
        List<byte> sng,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyList<IReadOnlyList<TrackerRow>> patsToWrite,
        (string Name, List<byte> L, List<byte> R)[] tablePairs,
        int numSids,
        int numCh,
        string sidModel,
        int multispeed,
        bool isNtsc)
    {
        sng.Add((byte)instruments.Count);
        foreach (InstrumentDef ins in instruments)
        {
            sng.Add(ins.Ad);
            sng.Add(ins.Sr);
            sng.Add((byte)(ins.WtPtr & 0xFF));
            sng.Add((byte)(ins.PtPtr & 0xFF));
            sng.Add((byte)(ins.FtPtr & 0xFF));
            sng.Add((byte)(ins.StPtr & 0xFF));
            sng.Add(ins.VibDelay);
            sng.Add(ins.GateTimer);
            sng.Add(ins.FirstWave);
            WriteFixedPaddedAscii(sng, ins.Name, 15, 16);
        }

        foreach (var (_, lefts, rights) in tablePairs)
        {
            sng.Add((byte)lefts.Count);
            sng.AddRange(lefts);
            sng.AddRange(rights);
        }

        sng.Add((byte)patsToWrite.Count);
        foreach (var pat in patsToWrite)
        {
            sng.Add((byte)(pat.Count + 1));
            foreach (var row in pat)
            {
                sng.Add(row.Note);
                sng.Add(row.Inst);
                sng.Add(row.Cmd);
                sng.Add(row.Data);
            }
            sng.Add(0xFF);
            sng.Add(0x00);
            sng.Add(0x00);
            sng.Add(0x00);
        }

        if (numSids >= 2)
        {
            byte sidModelB = sidModel == "8580" ? (byte)1 : (byte)0;
            sng.Add(0x1F); // GTULTRA Editor Info ID
            sng.Add(1);    // usefinevib
            sng.Add(1);    // optimizepulse
            sng.Add(1);    // optimizerealtime
            sng.Add((byte)(isNtsc ? 1 : 0)); // ntsc (0 = PAL, 1 = NTSC)
            sng.Add(sidModelB);
            Span<byte> u32 = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(u32, 0x0F00u);
            sng.AddRange(u32);
            BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)multispeed);
            sng.AddRange(u32);
            BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)numCh);
            sng.AddRange(u32);
            sng.Add(1);    // stereoMode
            sng.Add(0x9A); // Instrument Pan ID
            for (int i = 0; i < instruments.Count; i++)
                sng.Add(0x07); // Center pan default
            sng.Add(0x9B); // SIDTracker64 flag ID
            sng.Add(0);    // Disabled
        }
    }

    /// <summary>
    /// Ensure PSID v2/v3/v4 header chip-model flags (0x76..0x77), relocation bytes (0x78..0x79),
    /// and secondSIDAddress/thirdSIDAddress (0x7A/0x7B) conform strictly to HVSC SID_file_format.txt.
    /// </summary>
    public static byte[] PatchPsidHeaderFlags(
        byte[] sidBytes,
        string sidModel = "8580",
        int numSids = 1,
        int sid2Addr = DefaultSid2Address,
        int sid3Addr = DefaultSid3Address,
        IEnumerable<string>? sidModels = null,
        bool isNtsc = false)
    {
        byte[] buf = (byte[])sidBytes.Clone();
        if (buf.Length < Gt2Constants.PsidHeaderMinBytes)
            return buf;
        bool isPsid = buf[0] == (byte)'P' && buf[1] == (byte)'S' && buf[2] == (byte)'I' && buf[3] == (byte)'D';
        bool isRsid = buf[0] == (byte)'R' && buf[1] == (byte)'S' && buf[2] == (byte)'I' && buf[3] == (byte)'D';
        if (!isPsid && !isRsid)
            return buf;

        ushort ver = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(Gt2Constants.PsidVersionOffset, 2));
        int minModels = ver >= 4 ? 3 : (ver >= 3 ? 2 : 1);
        string[] models = ResolveSidModels(sidModel, Math.Max(numSids, minModels), sidModels);
        byte m1Bits = models[0] == "8580" ? Gt2Constants.PsidModel8580Bits : Gt2Constants.PsidModel6581Bits;

        if (ver >= 4 && numSids >= 3)
        {
            byte m2Bits = models[1] == "8580" ? (byte)0x80 : (byte)0x40;
            byte m3Bits = models[2] == "8580" ? (byte)0x02 : (byte)0x01;
            buf[Gt2Constants.PsidFlagsHighOffset] = (byte)((buf[Gt2Constants.PsidFlagsHighOffset] & ~0x03) | m3Bits);
            buf[Gt2Constants.PsidFlagsLowOffset] = (byte)((buf[Gt2Constants.PsidFlagsLowOffset] & ~0xF0) | m1Bits | m2Bits);
            buf[0x78] = 0x00; // startPage = 0
            buf[0x79] = 0x00; // pageLength = 0
            buf[Gt2Constants.PsidSecondSidAddrOffset] = EncodePsidSidAddr(sid2Addr);
            buf[Gt2Constants.PsidThirdSidAddrOffset] = EncodePsidSidAddr(sid3Addr);
        }
        else if (ver >= 3 && numSids >= 2)
        {
            byte m2Bits = models[1] == "8580" ? (byte)0x80 : (byte)0x40;
            buf[Gt2Constants.PsidFlagsLowOffset] = (byte)((buf[Gt2Constants.PsidFlagsLowOffset] & ~0xF0) | m1Bits | m2Bits);
            buf[Gt2Constants.PsidSecondSidAddrOffset] = EncodePsidSidAddr(sid2Addr);
        }
        else if (ver >= 2)
        {
            buf[Gt2Constants.PsidFlagsLowOffset] = (byte)((buf[Gt2Constants.PsidFlagsLowOffset] & ~0x30) | m1Bits);
        }

        if (ver >= 2)
            buf[Gt2Constants.PsidFlagsLowOffset] = (byte)((buf[Gt2Constants.PsidFlagsLowOffset] & ~0x0C) | (isNtsc ? 0x08 : 0x04));

        return buf;
    }

    /// <summary>
    /// Relocate a 6-channel (or 9-channel) GTS5 <c>.sng</c> into a PSID v3 (or v4) <c>.sid</c> using GTUltra <c>gt2reloc.exe</c>.
    /// </summary>
    public static (bool Ok, string SidPath, int BinSize, int ZxSize) RelocateDualSid(
        byte[] sngBytes,
        string sngPath,
        string sidPath,
        string sidModel = "8580",
        int multispeed = 1,
        int numSids = 2,
        int sid2Addr = DefaultSid2Address,
        bool commit = true,
        IEnumerable<string>? sidModels = null,
        Action<string>? log = null,
        string? gtUltraRelocExplicit = null,
        bool isNtsc = false,
        int? maxRamBytes = null)
    {
        string? gtultraReloc = !string.IsNullOrWhiteSpace(gtUltraRelocExplicit)
            ? (File.Exists(gtUltraRelocExplicit) ? gtUltraRelocExplicit : null)
            : FindGtUltraReloc();
        if (gtultraReloc is null)
        {
            if (commit)
                File.WriteAllBytes(sngPath, sngBytes);
            log?.Invoke("  -> WARN: GTUltra gt2reloc executable not found; .sid relocation skipped (configure GTULTRA_RELOC or PATH).");
            return (false, sidPath, 0, 0);
        }

        byte sid2Byte = EncodePsidSidAddr(sid2Addr);
        if (sid2Addr != DefaultSid2Address)
        {
            throw new ArgumentException(
                $"GTUltra CLI relocator only assembles SID2BASE=$D420 (got 0x{sid2Addr:X4}). Use default 0xD420.",
                nameof(sid2Addr));
        }

        int numCh = numSids * VoicesPerSid;
        string outDir = Path.GetDirectoryName(Path.GetFullPath(sngPath)) ?? ".";
        Directory.CreateDirectory(outDir);

        string uid = $"_d{Environment.ProcessId & 0xFFFF:x4}_{Guid.NewGuid():N}"[..16];
        string tmpSngN = uid + ".sng";
        string tmpSidN = uid + ".sid";
        string tmpBinN = uid + ".bin";
        string tmpSng = Path.Combine(outDir, tmpSngN);
        string tmpSid = Path.Combine(outDir, tmpSidN);
        string tmpBin = Path.Combine(outDir, tmpBinN);

        string uFlag = $"-U{numCh:X}";
        string msFlag = $"-S{multispeed}";
        int binSize = 0;

        try
        {
            File.WriteAllBytes(tmpSng, sngBytes);

            if (!RunReloc(gtultraReloc, outDir, $"{tmpSngN} {tmpBinN} {uFlag} -B1 -W10 -ZFE {msFlag}")
                || !File.Exists(tmpBin)
                || new FileInfo(tmpBin).Length == 0)
            {
                if (commit)
                    File.WriteAllBytes(sngPath, sngBytes);
                log?.Invoke("  -> ERROR running GTUltra gt2reloc (BIN); .sid not written (check GTULTRA_RELOC or PATH).");
                return (false, sidPath, 0, 0);
            }

            binSize = (int)new FileInfo(tmpBin).Length;
            if (!commit)
                return (true, sidPath, binSize, 0);

            bool shouldCommit = !maxRamBytes.HasValue || binSize <= maxRamBytes.Value;
            if (shouldCommit)
            {
                File.WriteAllBytes(sngPath, sngBytes);
                if (!RunReloc(gtultraReloc, outDir, $"{tmpSngN} {tmpSidN} {uFlag} -B1 -W10 -ZFE {msFlag}")
                    || !File.Exists(tmpSid)
                    || new FileInfo(tmpSid).Length == 0)
                {
                    log?.Invoke("  -> ERROR running GTUltra gt2reloc (SID); .sid not written (check GTULTRA_RELOC or PATH).");
                    return (false, sidPath, 0, 0);
                }

                byte[] rawSid = File.ReadAllBytes(tmpSid);
                if (rawSid.Length < Gt2Constants.PsidHeaderMinBytes)
                {
                    log?.Invoke($"  -> ERROR running GTUltra gt2reloc: produced invalid/empty .sid ({rawSid.Length} B); check GTULTRA_RELOC or PATH.");
                    return (false, sidPath, 0, 0);
                }

                byte[] patchedSid = PatchPsidHeaderFlags(rawSid, sidModel, numSids, sid2Addr, DefaultSid3Address, sidModels, isNtsc);

                if (patchedSid.Length < Gt2Constants.PsidHeaderMinBytes || patchedSid[0] != (byte)'P' || patchedSid[1] != (byte)'S' || patchedSid[2] != (byte)'I' || patchedSid[3] != (byte)'D')
                {
                    log?.Invoke("  -> ERROR running GTUltra gt2reloc: invalid PSID output header; .sid not written (check GTULTRA_RELOC or PATH).");
                    return (false, sidPath, 0, 0);
                }

                ushort ver = BinaryPrimitives.ReadUInt16BigEndian(patchedSid.AsSpan(4, 2));
                int expVer = numSids == 2 ? 3 : 4;
                byte sid3Byte = EncodePsidSidAddr(DefaultSid3Address);
                if (ver != expVer
                    || patchedSid[Gt2Constants.PsidSecondSidAddrOffset] != sid2Byte
                    || (numSids >= 3 && patchedSid[Gt2Constants.PsidThirdSidAddrOffset] != sid3Byte))
                {
                    log?.Invoke("  -> ERROR running GTUltra gt2reloc: unexpected PSID version/SID address; .sid not written.");
                    return (false, sidPath, 0, 0);
                }

                File.WriteAllBytes(sidPath, patchedSid);
            }
            else
            {
                return (false, sidPath, binSize, 0);
            }
        }
        finally
        {
            foreach (string p in new[] { tmpSng, tmpSid, tmpBin })
            {
                try
                {
                    if (File.Exists(p))
                        File.Delete(p);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        return (true, sidPath, binSize, 0);
    }

    private static bool RunReloc(string exePath, string workingDir, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = args,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        });
        if (proc is null)
            return false;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        Task.WaitAll(outTask, errTask);
        return proc.ExitCode == 0;
    }

    /// <summary>
    /// Extend track/event <see cref="QuantizedEvent.PrefCh"/> assignments from 3-voice (0..2)
    /// to 6-voice Dual-SID (0..5) using musical-role hierarchy.
    /// </summary>
    public static void AssignDualSidRoles(IList<QuantizedEvent> cleanEvents, int numSids = 2)
    {
        if (numSids < 2 || cleanEvents.Count == 0)
            return;

        var byRoleTrk = new Dictionary<int, Dictionary<int, List<QuantizedEvent>>>
        {
            [0] = new(),
            [1] = new(),
            [2] = new(),
        };

        foreach (QuantizedEvent ev in cleanEvents)
        {
            if (ev.LockCh is not null && ev.LockCh != 0)
                continue;
            if (ev.PrefCh is int pc && (pc == 0 || pc == 1 || pc == 2))
            {
                if (!byRoleTrk[pc].TryGetValue(ev.Trk, out var list))
                {
                    list = [];
                    byRoleTrk[pc][ev.Trk] = list;
                }
                list.Add(ev);
            }
        }

        // 1. Multiple tracks competing for Ch 0 (Lead) -> spill overlapping secondary leads to Ch 3
        var leadTrks = byRoleTrk[0];
        if (leadTrks.Count >= 2)
        {
            var rankedLeads = leadTrks.Keys
                .OrderByDescending(t => leadTrks[t].Average(e => e.Prio))
                .ThenByDescending(t => leadTrks[t].Count)
                .ThenByDescending(t => leadTrks[t].Average(e => e.Pitch))
                .ToList();

            int primLead = rankedLeads[0];
            var primSpans = leadTrks[primLead].Select(e => (e.R0, e.R1)).ToList();
            foreach (int t in rankedLeads.Skip(1))
            {
                var tEvs = leadTrks[t];
                int ovl = tEvs.Count(e => primSpans.Any(p => p.R0 < e.R1 && p.R1 > e.R0));
                if (ovl >= Math.Max(1, (int)(0.15 * tEvs.Count)))
                {
                    foreach (var e in tEvs)
                        e.PrefCh = 3;
                }
            }
        }

        // 2. Multiple tracks competing for Ch 1 (Harmony) -> spill overlapping secondary harmony to Ch 4
        var harmTrks = byRoleTrk[1];
        if (harmTrks.Count >= 2)
        {
            var rankedHarm = harmTrks.Keys
                .OrderByDescending(t => harmTrks[t].Average(e => e.Prio))
                .ThenByDescending(t => harmTrks[t].Count)
                .ToList();

            int primHarm = rankedHarm[0];
            var primHSpans = harmTrks[primHarm].Select(e => (e.R0, e.R1)).ToList();
            foreach (int t in rankedHarm.Skip(1))
            {
                var tEvs = harmTrks[t];
                int ovl = tEvs.Count(e => primHSpans.Any(p => p.R0 < e.R1 && p.R1 > e.R0));
                if (ovl >= Math.Max(1, (int)(0.15 * tEvs.Count)))
                {
                    foreach (var e in tEvs)
                        e.PrefCh = 4;
                }
            }
        }

        // 3. Multiple tracks competing for Ch 2 (Bass) -> spill overlapping secondary bass to Ch 5
        var bassTrks = byRoleTrk[2];
        if (bassTrks.Count >= 2)
        {
            var rankedBass = bassTrks.Keys
                .OrderBy(t => MusicMath.Round(bassTrks[t].Average(e => e.Pitch), 1))
                .ThenByDescending(t => bassTrks[t].Count)
                .ToList();

            int primBass = rankedBass[0];
            var primBSpans = bassTrks[primBass].Select(e => (e.R0, e.R1)).ToList();
            foreach (int t in rankedBass.Skip(1))
            {
                var tEvs = bassTrks[t];
                int ovl = tEvs.Count(e => primBSpans.Any(p => p.R0 < e.R1 && p.R1 > e.R0));
                if (ovl >= Math.Max(1, (int)(0.15 * tEvs.Count)))
                {
                    foreach (var e in tEvs)
                        e.PrefCh = 5;
                }
            }
        }
    }
}
