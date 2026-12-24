using System.Text;
using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

/// <summary>
/// GoatTracker 2 <c>.ins</c> (<c>GTI5</c>) binary encoder and decoder for <see cref="SidFontLayer"/> / <see cref="SidFontEntry"/>.
/// </summary>
public static class SidFontInsCodec
{
    public const int HeaderSize = 29; // 4 ("GTI5") + 9 params + 16 name

    /// <summary>
    /// Exports a <see cref="SidFontLayer"/> into the converter's <see cref="InstrumentDef"/> list and
    /// <see cref="SongTables"/> via <paramref name="emitter"/>, normalizing an empty filter voice mask
    /// to <c>0x01</c> so chip-global mask assignment stays with <see cref="Stage3Fx"/>.
    /// </summary>
    public static int? ExportLayerAsInstrument(
        SidFontLayer layer,
        string instrumentName,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        int? baseProg = null,
        bool isPerc = false)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(instruments);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(emitter);

        NativeSidGenome genome = layer.ResolveGenome();
        NativeFilterSpec filter = layer.ResolveFilter();
        if (filter.FiltEnabled != 0 && (filter.FiltVoiceMask & 0x07) == 0)
            filter = filter with { FiltVoiceMask = 0x01 };

        bool is6581 = string.Equals(layer.Chip, "6581", StringComparison.OrdinalIgnoreCase);
        string safeName = string.IsNullOrWhiteSpace(instrumentName) ? "SidFont Inst" : instrumentName.Trim();

        int? idOpt = GenomeTables.ExportGenomeAsInstrument(
            instruments,
            tables,
            emitter,
            in genome,
            safeName,
            baseProg: baseProg,
            isPerc: isPerc,
            perNoteFilter: filter.FiltEnabled != 0 ? filter : null,
            is6581: is6581);
        if (idOpt is { } idVal && idVal >= 1 && idVal <= instruments.Count && filter.FiltEnabled == 0)
            instruments[idVal - 1].IsExplicitlyDryLayer = true;
        return idOpt;
    }

    public static void ExportToInsFile(
        string path,
        SidFontLayer layer,
        string instrumentName,
        int multispeed = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        byte[] bytes = ExportToInsBytes(layer, instrumentName, multispeed);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, bytes);
    }

    public static byte[] ExportToInsBytes(
        SidFontLayer layer,
        string instrumentName,
        int multispeed = 1)
    {
        ArgumentNullException.ThrowIfNull(layer);
        _ = multispeed;

        NativeSidGenome genome = layer.ResolveGenome();
        NativeFilterSpec filter = layer.ResolveFilter();
        bool is6581 = string.Equals(layer.Chip, "6581", StringComparison.OrdinalIgnoreCase);

        var instruments = new List<InstrumentDef>(1);
        var tables = new SongTables();
        var emitter = new TableEmitter();

        string safeName = string.IsNullOrWhiteSpace(instrumentName) ? "SidFont Inst" : instrumentName.Trim();
        GenomeTables.ExportGenomeAsInstrument(
            instruments,
            tables,
            emitter,
            in genome,
            safeName,
            perNoteFilter: filter.FiltEnabled != 0 ? filter : null,
            is6581: is6581);

        InstrumentDef ins = instruments[0];

        using var ms = new MemoryStream(128);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write("GTI5"u8);
        bw.Write(ins.Ad);
        bw.Write(ins.Sr);
        bw.Write((byte)Math.Clamp(ins.WtPtr, 0, 255));
        bw.Write((byte)Math.Clamp(ins.PtPtr, 0, 255));
        bw.Write((byte)Math.Clamp(ins.FtPtr, 0, 255));
        bw.Write((byte)Math.Clamp(ins.StPtr, 0, 255));
        bw.Write(ins.VibDelay);
        bw.Write(ins.GateTimer);
        bw.Write(ins.FirstWave);

        Span<byte> nameBuf = stackalloc byte[16];
        nameBuf.Clear();
        byte[] asciiName = Encoding.ASCII.GetBytes(ins.Name);
        int nameLen = Math.Min(16, asciiName.Length);
        asciiName.AsSpan(0, nameLen).CopyTo(nameBuf);
        bw.Write(nameBuf);

        WriteTable(bw, tables.WtL, tables.WtR);
        WriteTable(bw, tables.PtL, tables.PtR);
        WriteTable(bw, tables.FtL, tables.FtR);
        WriteTable(bw, tables.StL, tables.StR);

        bw.Flush();
        return ms.ToArray();
    }

    public static SidFontEntry ImportFromInsFile(
        string path,
        string? entryId = null,
        string chip = "8580",
        string? category = null,
        int? gmProgram = null,
        int? gmPercNote = null,
        int multispeed = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        byte[] bytes = File.ReadAllBytes(path);
        string fallbackName = Path.GetFileNameWithoutExtension(path);
        return ImportFromInsBytes(bytes, out _, out _, entryId, chip, category, gmProgram, gmPercNote, multispeed, fallbackName);
    }

    public static SidFontEntry ImportFromInsBytes(
        ReadOnlySpan<byte> data,
        string? entryId = null,
        string chip = "8580",
        string? category = null,
        int? gmProgram = null,
        int? gmPercNote = null,
        int multispeed = 1) =>
        ImportFromInsBytes(data, out _, out _, entryId, chip, category, gmProgram, gmPercNote, multispeed);

    public static SidFontEntry ImportFromInsBytes(
        ReadOnlySpan<byte> data,
        out bool approximate,
        out string notes,
        string? entryId = null,
        string chip = "8580",
        string? category = null,
        int? gmProgram = null,
        int? gmPercNote = null,
        int multispeed = 1,
        string? fallbackName = null)
    {
        if (data.Length < HeaderSize + 4)
            throw new InvalidDataException($"File is too small ({data.Length} bytes) to be a valid GoatTracker .ins file.");

        string magic = Encoding.ASCII.GetString(data[..4]);
        if (magic is not ("GTI5" or "GTI4" or "GTI3"))
            throw new InvalidDataException($"Unsupported .ins magic '{magic}' (expected GTI5).");

        int pos = 4;
        var ins = new InstrumentDef
        {
            Id = 1,
            Ad = data[pos++],
            Sr = data[pos++],
            WtPtr = data[pos++],
            PtPtr = data[pos++],
            FtPtr = data[pos++],
            StPtr = data[pos++],
            VibDelay = data[pos++],
            GateTimer = data[pos++],
            FirstWave = data[pos++],
            Name = ReadFixedAscii(data.Slice(pos, 16)),
        };
        pos += 16;

        if (string.IsNullOrWhiteSpace(ins.Name))
            ins.Name = string.IsNullOrWhiteSpace(fallbackName) ? "Imported GT2" : fallbackName.Trim();

        var tables = new SongTables();
        ReadTable(data, ref pos, tables.WtL, tables.WtR, "WT");
        ReadTable(data, ref pos, tables.PtL, tables.PtR, "PT");
        ReadTable(data, ref pos, tables.FtL, tables.FtR, "FT");
        ReadTable(data, ref pos, tables.StL, tables.StR, "ST");

        var (genome, filter, approx, readNotes) = GenomeTables.ReadGenomeDetailed(ins, tables, multispeed);
        if (ins.WtPtr == 0 && genome.WtLen == 0 && ins.FirstWave is >= 0x10 and <= 0xDF)
        {
            unsafe
            {
                genome.WtWave[0] = (byte)(ins.FirstWave | Gt2Constants.WaveGate);
                genome.WtNote[0] = 0x00;
            }
            genome.WtLen = 1;
            genome.WtLoop = -1;
            if (string.Equals(readNotes, "Missing or invalid WtPtr=0", StringComparison.Ordinal))
            {
                approx = false;
                readNotes = "";
            }
        }
        if (ins.PtPtr == 0 && genome.PtLen == 0 && !GenomeTables.GenomeUsesPulse(in genome))
            genome.PtInit = 0;
        approximate = approx;
        notes = readNotes;

        string normChip = string.Equals(chip, "6581", StringComparison.OrdinalIgnoreCase) ? "6581" : "8580";
        var layer = SidFontLayer.FromNative(in genome, in filter, normChip);
        bool needsFilter = filter.FiltEnabled != 0;

        var tier = new SidFontTier
        {
            Kind = needsFilter ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = [normChip],
            NeedsFilter = needsFilter,
            Loss = 0f,
            TableCost = layer.ComputeTableCost(),
            Layers = [layer],
        };

        var tags = new List<string> { "GT2", "Imported" };
        if (approximate)
            tags.Add("Approximate");

        string resolvedId = string.IsNullOrWhiteSpace(entryId)
            ? $"user:{SanitizeId(ins.Name)}"
            : entryId.Trim();

        string resolvedCat = string.IsNullOrWhiteSpace(category)
            ? (gmPercNote.HasValue ? SidFontCategories.Drums
               : gmProgram is >= 0 and <= 127 ? SidFontCategories.ForGmProgram(gmProgram.Value)
               : SidFontCategories.User)
            : category.Trim();

        return new SidFontEntry
        {
            Id = resolvedId,
            Name = ins.Name,
            Category = resolvedCat,
            Tags = tags,
            GmProgram = gmProgram,
            GmPercNote = gmPercNote,
            UserLocked = true,
            VelocityMode = "cutoff_and_sustain",
            Cells =
            [
                new SidFontCell
                {
                    Register = "any",
                    Duration = "any",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    LoudnessDb = 0f,
                    VisualId = null,
                    Tiers = [tier],
                }
            ],
        };
    }

    private static void WriteTable(BinaryWriter bw, IReadOnlyList<byte> colL, IReadOnlyList<byte> colR)
    {
        int len = Math.Min(255, Math.Min(colL.Count, colR.Count));
        bw.Write((byte)len);
        for (int i = 0; i < len; i++)
            bw.Write(colL[i]);
        for (int i = 0; i < len; i++)
            bw.Write(colR[i]);
    }

    private static void ReadTable(
        ReadOnlySpan<byte> data,
        ref int pos,
        List<byte> colL,
        List<byte> colR,
        string tableName)
    {
        if (pos >= data.Length)
            throw new InvalidDataException($"Truncated .ins file before {tableName} length byte.");

        int len = data[pos++];
        if (pos + len * 2 > data.Length)
            throw new InvalidDataException($"Truncated .ins file inside {tableName} table (len={len}).");

        for (int i = 0; i < len; i++)
            colL.Add(data[pos + i]);
        pos += len;

        for (int i = 0; i < len; i++)
            colR.Add(data[pos + i]);
        pos += len;
    }

    private static string ReadFixedAscii(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end < 0)
            end = bytes.Length;
        return Encoding.ASCII.GetString(bytes[..end]).Trim();
    }

    private static string SanitizeId(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == '_')
                sb.Append(c);
            else if (c is ' ' or '-' or '.')
                sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "imported_inst";
    }
}
