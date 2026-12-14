using System.Buffers.Binary;

namespace ChipForge.Core;

public sealed record PrgExportInspection(
    bool IsValidPsid,
    bool IsMultiSid,
    bool IsMultispeed,
    bool IsNtsc,
    bool IsTooLarge,
    ushort LoadAddress,
    int PayloadBytes,
    int Pages,
    IReadOnlyList<string> WarningKeys,
    string? ErrorKey);

public sealed record PrgExportResult(
    bool Ok,
    IReadOnlyList<string> WarningKeys,
    string? ErrorKey);

/// <summary>
/// Wraps a standard PSID v2+ file into an executable C64 .prg ($0801 BASIC SYS + raster IRQ player).
/// </summary>
public static class SidToPrgExporter
{
    private const ushort StubBase = 0x080D;
    private const ushort SrcStart = 0x0880;

    private static PrgExportInspection InvalidInspection(string errorKey) =>
        new(false, false, false, false, false, 0, 0, 0, [], errorKey);

    private static bool TryParsePsid(
        byte[] sid,
        out ushort loadAddr,
        out ushort initAddr,
        out ushort playAddr,
        out byte[] payload,
        out string? dataError)
    {
        loadAddr = 0;
        initAddr = 0;
        playAddr = 0;
        payload = [];
        dataError = null;

        if (sid.Length < 0x76 || sid[0] != 'P' || sid[1] != 'S' || sid[2] != 'I' || sid[3] != 'D')
        {
            dataError = "Not a valid PSID file.";
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x04, 2));
        if (version >= 2 && sid.Length < 0x7C)
        {
            dataError = "Not a valid PSID file.";
            return false;
        }

        ushort dataOffset = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x06, 2));
        loadAddr = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x08, 2));
        initAddr = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x0A, 2));
        playAddr = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x0C, 2));

        if (dataOffset >= sid.Length)
        {
            dataError = "PSID data offset out of range.";
            return false;
        }

        int payloadOffset = dataOffset;
        if (loadAddr == 0)
        {
            if (dataOffset + 2 > sid.Length)
            {
                dataError = "Missing embedded load address.";
                return false;
            }
            loadAddr = BinaryPrimitives.ReadUInt16LittleEndian(sid.AsSpan(dataOffset, 2));
            payloadOffset += 2;
        }

        payload = sid.AsSpan(payloadOffset).ToArray();
        if (payload.Length == 0)
        {
            dataError = "PSID payload is empty.";
            return false;
        }

        return true;
    }

    private static PrgExportInspection InspectSidBytes(byte[] sid, int multispeed = 1)
    {
        if (!TryParsePsid(sid, out ushort loadAddr, out _, out _, out byte[] payload, out _))
            return InvalidInspection("PrgErrInvalidPsid");

        ushort version = (ushort)((sid[4] << 8) | sid[5]);
        bool isMultiSid = version >= 2 && (sid[0x7A] != 0 || sid[0x7B] != 0);
        bool isMultispeed = multispeed != 1;
        bool isNtsc = version >= 2 && (sid[0x77] & 0x0C) == 0x08;
        int payloadBytes = payload.Length;
        int pages = (payloadBytes + 255) / 256;
        int copyEnd = loadAddr + pages * 256;
        bool overflowsC64Ram = copyEnd > 0x10000;
        bool isTooLarge = pages > 255 || (SrcStart + payloadBytes) > 0x10000 || overflowsC64Ram;

        var warnings = new List<string>(3);
        if (isMultiSid) warnings.Add("PrgWarnMultiSid");
        if (isMultispeed) warnings.Add("PrgWarnMultispeed");
        if (isNtsc) warnings.Add("PrgWarnNtsc");

        string? errorKey = pages > 255
            ? "PrgErrTooLarge"
            : (loadAddr < 0x0900 || overflowsC64Ram || (SrcStart + payloadBytes) > 0x10000
                ? "PrgErrLoadAddressOverlap"
                : null);

        return new PrgExportInspection(
            IsValidPsid: true,
            IsMultiSid: isMultiSid,
            IsMultispeed: isMultispeed,
            IsNtsc: isNtsc,
            IsTooLarge: isTooLarge,
            LoadAddress: loadAddr,
            PayloadBytes: payloadBytes,
            Pages: pages,
            WarningKeys: warnings,
            ErrorKey: errorKey);
    }

    public static PrgExportInspection InspectSidForPrg(string sidPath, int multispeed = 1)
    {
        if (string.IsNullOrWhiteSpace(sidPath) || !File.Exists(sidPath))
            return InvalidInspection("PrgErrInvalidPsid");

        return InspectSidBytes(File.ReadAllBytes(sidPath), multispeed);
    }

    public static PrgExportResult TryExportPrgFromSid(string sidPath, string prgPath, int multispeed = 1)
    {
        if (string.IsNullOrWhiteSpace(sidPath) || !File.Exists(sidPath))
            return new PrgExportResult(false, [], "PrgErrInvalidPsid");

        byte[] sid = File.ReadAllBytes(sidPath);
        var inspection = InspectSidBytes(sid, multispeed);
        if (!inspection.IsValidPsid || inspection.ErrorKey is not null)
            return new PrgExportResult(false, inspection.WarningKeys, inspection.ErrorKey ?? "PrgErrInvalidPsid");

        ExportPrgFromSidBytes(sid, prgPath, sidPath);
        return new PrgExportResult(true, inspection.WarningKeys, null);
    }

    public static void ExportPrgFromSid(string sidPath, string prgPath)
    {
        byte[] sid = File.ReadAllBytes(sidPath);
        ExportPrgFromSidBytes(sid, prgPath, sidPath);
    }

    private static void ExportPrgFromSidBytes(byte[] sid, string prgPath, string sidSourceLabel)
    {
        if (!TryParsePsid(sid, out ushort loadAddr, out ushort initAddr, out ushort playAddr, out byte[] payload, out string? dataError))
            throw new InvalidDataException($"{dataError} ({sidSourceLabel})");

        // Build C64 PRG starting at $0801:
        // $0801: BASIC stub "10 SYS 2061" -> jumps to $080D
        // $080D: Copy payload from $0880 to loadAddr, JSR initAddr, install raster IRQ -> JSR playAddr
        if (loadAddr < 0x0900)
            throw new InvalidOperationException($"SID load address ${loadAddr:X4} overlaps C64 BASIC/player stub ($0801-$08FF).");

        int pages = (payload.Length + 255) / 256;
        int copyEnd = loadAddr + pages * 256;
        if (pages > 255 || (SrcStart + payload.Length) > 0x10000 || copyEnd > 0x10000)
            throw new InvalidOperationException($"SID payload ({payload.Length} bytes, {pages} pages, copy end ${copyEnd:X4}) exceeds C64 PRG limit (max 255 pages / $FFFF).");

        var code = new List<byte>();
        void Emit(params byte[] bytes) => code.AddRange(bytes);
        void EmitWord(ushort w) { code.Add((byte)(w & 0xFF)); code.Add((byte)(w >> 8)); }

        // SEI
        Emit(0x78);
        // Copy payload from SrcStart ($0880) to loadAddr using ZP $FB/$FC (src) and $FD/$FE (dst)
        Emit(0xA9, (byte)(SrcStart & 0xFF), 0x85, 0xFB); // LDA #<SrcStart; STA $FB
        Emit(0xA9, (byte)(SrcStart >> 8),   0x85, 0xFC); // LDA #>SrcStart; STA $FC
        Emit(0xA9, (byte)(loadAddr & 0xFF), 0x85, 0xFD); // LDA #<loadAddr; STA $FD
        Emit(0xA9, (byte)(loadAddr >> 8),   0x85, 0xFE); // LDA #>loadAddr; STA $FE

        Emit(0xA2, (byte)pages); // LDX #pages
        Emit(0xA0, 0x00);        // LDY #0
        int copyLoopOffset = code.Count;
        Emit(0xB1, 0xFB);        // LDA ($FB),Y
        Emit(0x91, 0xFD);        // STA ($FD),Y
        Emit(0xC8);              // INY
        Emit(0xD0, unchecked((byte)(copyLoopOffset - (code.Count + 2)))); // BNE copyLoop
        Emit(0xE6, 0xFC);        // INC $FC
        Emit(0xE6, 0xFE);        // INC $FE
        Emit(0xCA);              // DEX
        Emit(0xD0, unchecked((byte)(copyLoopOffset - (code.Count + 2)))); // BNE copyLoop

        // Call SID init (A = 0)
        Emit(0xA9, 0x00);
        Emit(0x20); EmitWord(initAddr);

        // Disable CIA IRQs, set raster IRQ at line $32
        Emit(0xA9, 0x7F, 0x8D, 0x0D, 0xDC); // LDA #$7F; STA $DC0D
        Emit(0x2C, 0x0D, 0xDC);             // BIT $DC0D
        Emit(0xA9, 0x01, 0x8D, 0x1A, 0xD0); // LDA #$01; STA $D01A
        Emit(0xA9, 0x32, 0x8D, 0x12, 0xD0); // LDA #$32; STA $D012
        Emit(0xAD, 0x11, 0xD0, 0x29, 0x7F, 0x8D, 0x11, 0xD0); // clear raster MSB

        int irqAddrPatchPos = code.Count;
        Emit(0xA9, 0x00, 0x8D, 0x14, 0x03); // LDA #<irq; STA $0314
        Emit(0xA9, 0x00, 0x8D, 0x15, 0x03); // LDA #>irq; STA $0315
        Emit(0x58);                         // CLI
        Emit(0x4C); EmitWord((ushort)(StubBase + code.Count - 1)); // JMP * (idle loop)

        ushort irqAddr = (ushort)(StubBase + code.Count);
        code[irqAddrPatchPos + 1] = (byte)(irqAddr & 0xFF);
        code[irqAddrPatchPos + 6] = (byte)(irqAddr >> 8);

        // Raster IRQ handler: ack VIC, JSR playAddr, JMP $EA81
        Emit(0xCE, 0x19, 0xD0);             // DEC $D019
        Emit(0x20); EmitWord(playAddr);     // JSR playAddr
        Emit(0x4C, 0x81, 0xEA);             // JMP $EA81

        if (StubBase + code.Count > SrcStart)
            throw new InvalidOperationException("C64 player stub exceeded reserved header space.");

        byte[] basicStub =
        [
            0x01, 0x08,             // PRG load address $0801
            0x0B, 0x08,             // Next BASIC line $080B
            0x0A, 0x00,             // Line 10
            0x9E,                   // SYS token
            (byte)'2', (byte)'0', (byte)'6', (byte)'1', // "2061" ($080D)
            0x00, 0x00, 0x00        // End of BASIC program
        ];

        int totalLen = 2 + (SrcStart - 0x0801) + payload.Length;
        byte[] prg = new byte[totalLen];
        Array.Copy(basicStub, 0, prg, 0, basicStub.Length);
        Array.Copy(code.ToArray(), 0, prg, 2 + (StubBase - 0x0801), code.Count);
        Array.Copy(payload, 0, prg, 2 + (SrcStart - 0x0801), payload.Length);

        File.WriteAllBytes(prgPath, prg);
    }
}
