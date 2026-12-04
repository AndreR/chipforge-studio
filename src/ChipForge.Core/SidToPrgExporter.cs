using System.Buffers.Binary;

namespace ChipForge.Core;

/// <summary>
/// Wraps a standard PSID v2+ file into an executable C64 .prg ($0801 BASIC SYS + raster IRQ player).
/// </summary>
public static class SidToPrgExporter
{
    public static void ExportPrgFromSid(string sidPath, string prgPath)
    {
        byte[] sid = File.ReadAllBytes(sidPath);
        if (sid.Length < 0x7C || sid[0] != 'P' || sid[1] != 'S' || sid[2] != 'I' || sid[3] != 'D')
            throw new InvalidDataException($"Not a valid PSID file: {sidPath}");

        ushort dataOffset = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x06, 2));
        ushort loadAddr = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x08, 2));
        ushort initAddr = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x0A, 2));
        ushort playAddr = BinaryPrimitives.ReadUInt16BigEndian(sid.AsSpan(0x0C, 2));

        if (dataOffset >= sid.Length)
            throw new InvalidDataException("PSID data offset out of range.");

        int payloadOffset = dataOffset;
        if (loadAddr == 0)
        {
            if (dataOffset + 2 > sid.Length)
                throw new InvalidDataException("Missing embedded load address.");
            loadAddr = BinaryPrimitives.ReadUInt16LittleEndian(sid.AsSpan(dataOffset, 2));
            payloadOffset += 2;
        }

        byte[] payload = sid.AsSpan(payloadOffset).ToArray();
        if (payload.Length == 0)
            throw new InvalidDataException("PSID payload is empty.");

        // Build C64 PRG starting at $0801:
        // $0801: BASIC stub "10 SYS 2061" -> jumps to $080D
        // $080D: Copy payload from $0860 to loadAddr, JSR initAddr, install raster IRQ -> JSR playAddr
        const ushort stubBase = 0x080D;
        const ushort srcStart = 0x0880;
        if (loadAddr < 0x0900)
            throw new InvalidOperationException($"SID load address ${loadAddr:X4} overlaps C64 BASIC/player stub ($0801-$08FF).");

        var code = new List<byte>();
        void Emit(params byte[] bytes) => code.AddRange(bytes);
        void EmitWord(ushort w) { code.Add((byte)(w & 0xFF)); code.Add((byte)(w >> 8)); }

        // SEI
        Emit(0x78);
        // Copy payload from srcStart ($0860) to loadAddr using ZP $FB/$FC (src) and $FD/$FE (dst)
        Emit(0xA9, (byte)(srcStart & 0xFF), 0x85, 0xFB); // LDA #<srcStart; STA $FB
        Emit(0xA9, (byte)(srcStart >> 8),   0x85, 0xFC); // LDA #>srcStart; STA $FC
        Emit(0xA9, (byte)(loadAddr & 0xFF), 0x85, 0xFD); // LDA #<loadAddr; STA $FD
        Emit(0xA9, (byte)(loadAddr >> 8),   0x85, 0xFE); // LDA #>loadAddr; STA $FE

        ushort pages = (ushort)((payload.Length + 255) / 256);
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
        Emit(0x4C); EmitWord((ushort)(stubBase + code.Count - 1)); // JMP * (idle loop)

        ushort irqAddr = (ushort)(stubBase + code.Count);
        code[irqAddrPatchPos + 1] = (byte)(irqAddr & 0xFF);
        code[irqAddrPatchPos + 6] = (byte)(irqAddr >> 8);

        // Raster IRQ handler: ack VIC, JSR playAddr, JMP $EA81
        Emit(0xCE, 0x19, 0xD0);             // DEC $D019
        Emit(0x20); EmitWord(playAddr);     // JSR playAddr
        Emit(0x4C, 0x81, 0xEA);             // JMP $EA81

        if (stubBase + code.Count > srcStart)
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

        int totalLen = 2 + (srcStart - 0x0801) + payload.Length;
        byte[] prg = new byte[totalLen];
        Array.Copy(basicStub, 0, prg, 0, basicStub.Length);
        Array.Copy(code.ToArray(), 0, prg, 2 + (stubBase - 0x0801), code.Count);
        Array.Copy(payload, 0, prg, 2 + (srcStart - 0x0801), payload.Length);

        File.WriteAllBytes(prgPath, prg);
    }
}
