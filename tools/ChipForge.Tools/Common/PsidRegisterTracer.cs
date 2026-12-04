using System.Buffers.Binary;
using System.Text;

namespace ChipForge.Tools.Common;

public sealed record PsidHeader(
    string Magic,
    ushort Version,
    ushort LoadAddress,
    ushort InitAddress,
    ushort PlayAddress,
    ushort Songs,
    ushort StartSong,
    uint SpeedMask,
    string Name,
    string Author,
    string Released,
    bool Is8580,
    bool IsNtsc);

public sealed class PsidRegisterTracer
{
    private readonly byte[] _ram = new byte[65536];
    private readonly byte[] _sid = new byte[32];

    private byte _a, _x, _y, _sp = 0xFD, _p = 0x24;
    private ushort _pc;
    private ushort _rasterCounter;
    private uint _lfsr = 0xACE1u;

    private const byte FlagC = 0x01;
    private const byte FlagZ = 0x02;
    private const byte FlagI = 0x04;
    private const byte FlagD = 0x08;
    private const byte FlagB = 0x10;
    private const byte FlagU = 0x20;
    private const byte FlagV = 0x40;
    private const byte FlagN = 0x80;

    public static bool TryParse(byte[] data, out PsidHeader header, out int payloadOffset, out ushort loadAddr)
    {
        header = default!;
        payloadOffset = 0;
        loadAddr = 0;

        if (data.Length < 0x78)
            return false;

        string magic = Encoding.ASCII.GetString(data, 0, 4);
        if (magic is not ("PSID" or "RSID"))
            return false;

        ushort version = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4, 2));
        ushort dataOffset = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6, 2));
        ushort hdrLoad = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8, 2));
        ushort initAddr = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(10, 2));
        ushort playAddr = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(12, 2));
        ushort songs = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(14, 2));
        ushort startSong = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(16, 2));
        uint speed = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(18, 4));

        string ReadStr(int off)
        {
            var span = data.AsSpan(off, 32);
            int zero = span.IndexOf((byte)0);
            if (zero >= 0) span = span[..zero];
            return Encoding.Latin1.GetString(span).Trim();
        }

        ushort flags = version >= 2 && data.Length >= 0x78 ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0x76, 2)) : (ushort)0;
        bool isNtsc = ((flags >> 2) & 0x03) == 2;
        int sidModelBits = (flags >> 4) & 0x03;
        bool is8580 = sidModelBits == 2;

        if (dataOffset >= data.Length)
            return false;

        payloadOffset = dataOffset;
        loadAddr = hdrLoad;
        if (loadAddr == 0)
        {
            if (payloadOffset + 2 > data.Length)
                return false;
            loadAddr = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payloadOffset, 2));
            payloadOffset += 2;
        }

        if (initAddr == 0)
            initAddr = loadAddr;

        header = new PsidHeader(
            magic,
            version,
            loadAddr,
            initAddr,
            playAddr,
            Math.Max((ushort)1, songs),
            Math.Clamp(startSong, (ushort)1, Math.Max((ushort)1, songs)),
            speed,
            ReadStr(0x16),
            ReadStr(0x36),
            ReadStr(0x56),
            is8580,
            isNtsc);
        return true;
    }

    public List<byte[]> TraceSongFrames(byte[] psidData, int subtuneZeroBased, int numFrames)
    {
        if (!TryParse(psidData, out var hdr, out int payOff, out ushort loadAddr))
            return [];
        if (hdr.Magic == "RSID" || hdr.PlayAddress == 0)
            return [];

        Array.Clear(_ram);
        Array.Clear(_sid);
        int copyLen = Math.Min(psidData.Length - payOff, 65536 - loadAddr);
        if (copyLen <= 0)
            return [];
        Buffer.BlockCopy(psidData, payOff, _ram, loadAddr, copyLen);

        // Minimal KERNAL/IRQ stubs so players doing RTI/RTS via vectors don't hang
        _ram[0x0314] = 0x31; _ram[0x0315] = 0xEA;
        _ram[0xEA31] = 0x40; // RTI
        _ram[0xFFFE] = 0x48; _ram[0xFFFF] = 0xFF;
        _ram[0xFF48] = 0x40; // RTI
        _ram[0x0001] = 0x37; // C64 port default

        // Run init(A = subtune)
        _a = (byte)Math.Clamp(subtuneZeroBased, 0, hdr.Songs - 1);
        _x = 0;
        _y = 0;
        _sp = 0xFD;
        _p = (byte)(FlagU | FlagI);
        ExecuteSubroutine(hdr.InitAddress, 250_000);

        var frames = new List<byte[]>(numFrames);
        for (int f = 0; f < numFrames; f++)
        {
            _rasterCounter = 0;
            ExecuteSubroutine(hdr.PlayAddress, 35_000);
            var snap = new byte[25];
            Buffer.BlockCopy(_sid, 0, snap, 0, 25);
            frames.Add(snap);
        }
        return frames;
    }

    private void ExecuteSubroutine(ushort entryAddr, int maxSteps)
    {
        const ushort sentinel = 0xFEFE;
        _ram[sentinel] = 0x00; // BRK
        Push((byte)((sentinel - 1) >> 8));
        Push((byte)((sentinel - 1) & 0xFF));
        _pc = entryAddr;

        for (int step = 0; step < maxSteps; step++)
        {
            if (_pc == sentinel || _pc == sentinel - 1)
                break;
            byte op = Read(_pc++);
            if (!StepOpcode(op))
                break;
        }
    }

    private byte Read(ushort addr)
    {
        if (addr == 0xD012)
        {
            _rasterCounter = (ushort)((_rasterCounter + 17) & 0xFF);
            return (byte)_rasterCounter;
        }
        if (addr == 0xD41B)
        {
            uint bit = ((_lfsr >> 0) ^ (_lfsr >> 2) ^ (_lfsr >> 3) ^ (_lfsr >> 5)) & 1u;
            _lfsr = (_lfsr >> 1) | (bit << 15);
            return (byte)(_lfsr & 0xFF);
        }
        if (addr is >= 0xD400 and <= 0xD41F)
            return _sid[addr - 0xD400];
        return _ram[addr];
    }

    private void Write(ushort addr, byte val)
    {
        if (addr is >= 0xD400 and <= 0xD7FF)
        {
            _sid[addr & 0x1F] = val;
            return;
        }
        _ram[addr] = val;
    }

    private ushort Read16(ushort addr) => (ushort)(Read(addr) | (Read((ushort)(addr + 1)) << 8));
    private ushort Read16Zp(byte zp) => (ushort)(_ram[zp] | (_ram[(byte)(zp + 1)] << 8));

    private void Push(byte v) => _ram[0x0100 | _sp--] = v;
    private byte Pop() => _ram[0x0100 | ++_sp];

    private void SetFlag(byte f, bool on) { if (on) _p |= f; else _p &= (byte)~f; }
    private bool GetFlag(byte f) => (_p & f) != 0;
    private byte SetNz(byte v) { SetFlag(FlagZ, v == 0); SetFlag(FlagN, (v & 0x80) != 0); return v; }

    private ushort AddrImm() => _pc++;
    private ushort AddrZp() => Read(_pc++);
    private ushort AddrZpX() => (byte)(Read(_pc++) + _x);
    private ushort AddrZpY() => (byte)(Read(_pc++) + _y);
    private ushort AddrAbs() { ushort a = Read16(_pc); _pc += 2; return a; }
    private ushort AddrAbsX() { ushort a = (ushort)(Read16(_pc) + _x); _pc += 2; return a; }
    private ushort AddrAbsY() { ushort a = (ushort)(Read16(_pc) + _y); _pc += 2; return a; }
    private ushort AddrIndX() => Read16Zp((byte)(Read(_pc++) + _x));
    private ushort AddrIndY() => (ushort)(Read16Zp(Read(_pc++)) + _y);

    private void Branch(bool cond)
    {
        sbyte rel = (sbyte)Read(_pc++);
        if (cond) _pc = (ushort)(_pc + rel);
    }

    private void Cmp(byte reg, byte val)
    {
        int diff = reg - val;
        SetFlag(FlagC, reg >= val);
        SetNz((byte)diff);
    }

    private void Adc(byte val)
    {
        int c = GetFlag(FlagC) ? 1 : 0;
        if (GetFlag(FlagD))
        {
            int lo = (_a & 0x0F) + (val & 0x0F) + c;
            if (lo > 9) lo += 6;
            int hi = (_a >> 4) + (val >> 4) + (lo > 0x0F ? 1 : 0);
            SetFlag(FlagZ, ((_a + val + c) & 0xFF) == 0);
            SetFlag(FlagN, (hi & 0x08) != 0);
            SetFlag(FlagV, ((~(_a ^ val) & (_a ^ (hi << 4))) & 0x80) != 0);
            if (hi > 9) hi += 6;
            SetFlag(FlagC, hi > 0x0F);
            _a = (byte)(((hi & 0x0F) << 4) | (lo & 0x0F));
        }
        else
        {
            int sum = _a + val + c;
            SetFlag(FlagC, sum > 0xFF);
            SetFlag(FlagV, ((~(_a ^ val) & (_a ^ sum)) & 0x80) != 0);
            _a = SetNz((byte)sum);
        }
    }

    private void Sbc(byte val)
    {
        if (GetFlag(FlagD))
        {
            int c = GetFlag(FlagC) ? 0 : 1;
            int lo = (_a & 0x0F) - (val & 0x0F) - c;
            if (lo < 0) lo = ((lo - 6) & 0x0F) - 0x10;
            int hi = (_a >> 4) - (val >> 4) - (lo < 0 ? 1 : 0);
            int bin = _a - val - c;
            SetFlag(FlagC, bin >= 0);
            SetFlag(FlagZ, (bin & 0xFF) == 0);
            SetFlag(FlagN, (bin & 0x80) != 0);
            SetFlag(FlagV, (((_a ^ val) & (_a ^ bin)) & 0x80) != 0);
            if (hi < 0) hi -= 6;
            _a = (byte)(((hi & 0x0F) << 4) | (lo & 0x0F));
        }
        else
        {
            Adc((byte)~val);
        }
    }

    private byte Asl(byte v) { SetFlag(FlagC, (v & 0x80) != 0); return SetNz((byte)(v << 1)); }
    private byte Lsr(byte v) { SetFlag(FlagC, (v & 0x01) != 0); return SetNz((byte)(v >> 1)); }
    private byte Rol(byte v) { byte c = (byte)(GetFlag(FlagC) ? 1 : 0); SetFlag(FlagC, (v & 0x80) != 0); return SetNz((byte)((v << 1) | c)); }
    private byte Ror(byte v) { byte c = (byte)(GetFlag(FlagC) ? 0x80 : 0); SetFlag(FlagC, (v & 0x01) != 0); return SetNz((byte)((v >> 1) | c)); }

    private void BitTest(byte v)
    {
        SetFlag(FlagZ, (_a & v) == 0);
        SetFlag(FlagV, (v & 0x40) != 0);
        SetFlag(FlagN, (v & 0x80) != 0);
    }

    private bool StepOpcode(byte op)
    {
        switch (op)
        {
            // LDA
            case 0xA9: _a = SetNz(Read(AddrImm())); break;
            case 0xA5: _a = SetNz(Read(AddrZp())); break;
            case 0xB5: _a = SetNz(Read(AddrZpX())); break;
            case 0xAD: _a = SetNz(Read(AddrAbs())); break;
            case 0xBD: _a = SetNz(Read(AddrAbsX())); break;
            case 0xB9: _a = SetNz(Read(AddrAbsY())); break;
            case 0xA1: _a = SetNz(Read(AddrIndX())); break;
            case 0xB1: _a = SetNz(Read(AddrIndY())); break;
            // LDX
            case 0xA2: _x = SetNz(Read(AddrImm())); break;
            case 0xA6: _x = SetNz(Read(AddrZp())); break;
            case 0xB6: _x = SetNz(Read(AddrZpY())); break;
            case 0xAE: _x = SetNz(Read(AddrAbs())); break;
            case 0xBE: _x = SetNz(Read(AddrAbsY())); break;
            // LDY
            case 0xA0: _y = SetNz(Read(AddrImm())); break;
            case 0xA4: _y = SetNz(Read(AddrZp())); break;
            case 0xB4: _y = SetNz(Read(AddrZpX())); break;
            case 0xAC: _y = SetNz(Read(AddrAbs())); break;
            case 0xBC: _y = SetNz(Read(AddrAbsX())); break;
            // STA
            case 0x85: Write(AddrZp(), _a); break;
            case 0x95: Write(AddrZpX(), _a); break;
            case 0x8D: Write(AddrAbs(), _a); break;
            case 0x9D: Write(AddrAbsX(), _a); break;
            case 0x99: Write(AddrAbsY(), _a); break;
            case 0x81: Write(AddrIndX(), _a); break;
            case 0x91: Write(AddrIndY(), _a); break;
            // STX
            case 0x86: Write(AddrZp(), _x); break;
            case 0x96: Write(AddrZpY(), _x); break;
            case 0x8E: Write(AddrAbs(), _x); break;
            // STY
            case 0x84: Write(AddrZp(), _y); break;
            case 0x94: Write(AddrZpX(), _y); break;
            case 0x8C: Write(AddrAbs(), _y); break;
            // Transfers
            case 0xAA: _x = SetNz(_a); break;
            case 0x8A: _a = SetNz(_x); break;
            case 0xA8: _y = SetNz(_a); break;
            case 0x98: _a = SetNz(_y); break;
            case 0xBA: _x = SetNz(_sp); break;
            case 0x9A: _sp = _x; break;
            // Stack
            case 0x48: Push(_a); break;
            case 0x68: _a = SetNz(Pop()); break;
            case 0x08: Push((byte)(_p | FlagB | FlagU)); break;
            case 0x28: _p = (byte)((Pop() & ~FlagB) | FlagU); break;
            // Logic
            case 0x29: _a = SetNz((byte)(_a & Read(AddrImm()))); break;
            case 0x25: _a = SetNz((byte)(_a & Read(AddrZp()))); break;
            case 0x35: _a = SetNz((byte)(_a & Read(AddrZpX()))); break;
            case 0x2D: _a = SetNz((byte)(_a & Read(AddrAbs()))); break;
            case 0x3D: _a = SetNz((byte)(_a & Read(AddrAbsX()))); break;
            case 0x39: _a = SetNz((byte)(_a & Read(AddrAbsY()))); break;
            case 0x21: _a = SetNz((byte)(_a & Read(AddrIndX()))); break;
            case 0x31: _a = SetNz((byte)(_a & Read(AddrIndY()))); break;
            case 0x09: _a = SetNz((byte)(_a | Read(AddrImm()))); break;
            case 0x05: _a = SetNz((byte)(_a | Read(AddrZp()))); break;
            case 0x15: _a = SetNz((byte)(_a | Read(AddrZpX()))); break;
            case 0x0D: _a = SetNz((byte)(_a | Read(AddrAbs()))); break;
            case 0x1D: _a = SetNz((byte)(_a | Read(AddrAbsX()))); break;
            case 0x19: _a = SetNz((byte)(_a | Read(AddrAbsY()))); break;
            case 0x01: _a = SetNz((byte)(_a | Read(AddrIndX()))); break;
            case 0x11: _a = SetNz((byte)(_a | Read(AddrIndY()))); break;
            case 0x49: _a = SetNz((byte)(_a ^ Read(AddrImm()))); break;
            case 0x45: _a = SetNz((byte)(_a ^ Read(AddrZp()))); break;
            case 0x55: _a = SetNz((byte)(_a ^ Read(AddrZpX()))); break;
            case 0x4D: _a = SetNz((byte)(_a ^ Read(AddrAbs()))); break;
            case 0x5D: _a = SetNz((byte)(_a ^ Read(AddrAbsX()))); break;
            case 0x59: _a = SetNz((byte)(_a ^ Read(AddrAbsY()))); break;
            case 0x41: _a = SetNz((byte)(_a ^ Read(AddrIndX()))); break;
            case 0x51: _a = SetNz((byte)(_a ^ Read(AddrIndY()))); break;
            case 0x24: BitTest(Read(AddrZp())); break;
            case 0x2C: BitTest(Read(AddrAbs())); break;
            // Arithmetic
            case 0x69: Adc(Read(AddrImm())); break;
            case 0x65: Adc(Read(AddrZp())); break;
            case 0x75: Adc(Read(AddrZpX())); break;
            case 0x6D: Adc(Read(AddrAbs())); break;
            case 0x7D: Adc(Read(AddrAbsX())); break;
            case 0x79: Adc(Read(AddrAbsY())); break;
            case 0x61: Adc(Read(AddrIndX())); break;
            case 0x71: Adc(Read(AddrIndY())); break;
            case 0xE9: Sbc(Read(AddrImm())); break;
            case 0xE5: Sbc(Read(AddrZp())); break;
            case 0xF5: Sbc(Read(AddrZpX())); break;
            case 0xED: Sbc(Read(AddrAbs())); break;
            case 0xFD: Sbc(Read(AddrAbsX())); break;
            case 0xF9: Sbc(Read(AddrAbsY())); break;
            case 0xE1: Sbc(Read(AddrIndX())); break;
            case 0xF1: Sbc(Read(AddrIndY())); break;
            case 0xC9: Cmp(_a, Read(AddrImm())); break;
            case 0xC5: Cmp(_a, Read(AddrZp())); break;
            case 0xD5: Cmp(_a, Read(AddrZpX())); break;
            case 0xCD: Cmp(_a, Read(AddrAbs())); break;
            case 0xDD: Cmp(_a, Read(AddrAbsX())); break;
            case 0xD9: Cmp(_a, Read(AddrAbsY())); break;
            case 0xC1: Cmp(_a, Read(AddrIndX())); break;
            case 0xD1: Cmp(_a, Read(AddrIndY())); break;
            case 0xE0: Cmp(_x, Read(AddrImm())); break;
            case 0xE4: Cmp(_x, Read(AddrZp())); break;
            case 0xEC: Cmp(_x, Read(AddrAbs())); break;
            case 0xC0: Cmp(_y, Read(AddrImm())); break;
            case 0xC4: Cmp(_y, Read(AddrZp())); break;
            case 0xCC: Cmp(_y, Read(AddrAbs())); break;
            // Inc / Dec
            case 0xE6: { ushort a = AddrZp(); Write(a, SetNz((byte)(Read(a) + 1))); break; }
            case 0xF6: { ushort a = AddrZpX(); Write(a, SetNz((byte)(Read(a) + 1))); break; }
            case 0xEE: { ushort a = AddrAbs(); Write(a, SetNz((byte)(Read(a) + 1))); break; }
            case 0xFE: { ushort a = AddrAbsX(); Write(a, SetNz((byte)(Read(a) + 1))); break; }
            case 0xC6: { ushort a = AddrZp(); Write(a, SetNz((byte)(Read(a) - 1))); break; }
            case 0xD6: { ushort a = AddrZpX(); Write(a, SetNz((byte)(Read(a) - 1))); break; }
            case 0xCE: { ushort a = AddrAbs(); Write(a, SetNz((byte)(Read(a) - 1))); break; }
            case 0xDE: { ushort a = AddrAbsX(); Write(a, SetNz((byte)(Read(a) - 1))); break; }
            case 0xE8: _x = SetNz((byte)(_x + 1)); break;
            case 0xCA: _x = SetNz((byte)(_x - 1)); break;
            case 0xC8: _y = SetNz((byte)(_y + 1)); break;
            case 0x88: _y = SetNz((byte)(_y - 1)); break;
            // Shifts
            case 0x0A: _a = Asl(_a); break;
            case 0x06: { ushort a = AddrZp(); Write(a, Asl(Read(a))); break; }
            case 0x16: { ushort a = AddrZpX(); Write(a, Asl(Read(a))); break; }
            case 0x0E: { ushort a = AddrAbs(); Write(a, Asl(Read(a))); break; }
            case 0x1E: { ushort a = AddrAbsX(); Write(a, Asl(Read(a))); break; }
            case 0x4A: _a = Lsr(_a); break;
            case 0x46: { ushort a = AddrZp(); Write(a, Lsr(Read(a))); break; }
            case 0x56: { ushort a = AddrZpX(); Write(a, Lsr(Read(a))); break; }
            case 0x4E: { ushort a = AddrAbs(); Write(a, Lsr(Read(a))); break; }
            case 0x5E: { ushort a = AddrAbsX(); Write(a, Lsr(Read(a))); break; }
            case 0x2A: _a = Rol(_a); break;
            case 0x26: { ushort a = AddrZp(); Write(a, Rol(Read(a))); break; }
            case 0x36: { ushort a = AddrZpX(); Write(a, Rol(Read(a))); break; }
            case 0x2E: { ushort a = AddrAbs(); Write(a, Rol(Read(a))); break; }
            case 0x3E: { ushort a = AddrAbsX(); Write(a, Rol(Read(a))); break; }
            case 0x6A: _a = Ror(_a); break;
            case 0x66: { ushort a = AddrZp(); Write(a, Ror(Read(a))); break; }
            case 0x76: { ushort a = AddrZpX(); Write(a, Ror(Read(a))); break; }
            case 0x6E: { ushort a = AddrAbs(); Write(a, Ror(Read(a))); break; }
            case 0x7E: { ushort a = AddrAbsX(); Write(a, Ror(Read(a))); break; }
            // Jumps & Branches
            case 0x4C: _pc = AddrAbs(); break;
            case 0x6C:
            {
                ushort ptr = AddrAbs();
                byte lo = Read(ptr);
                byte hi = Read((ushort)((ptr & 0xFF00) | ((ptr + 1) & 0x00FF)));
                _pc = (ushort)(lo | (hi << 8));
                break;
            }
            case 0x20:
            {
                ushort target = AddrAbs();
                ushort ret = (ushort)(_pc - 1);
                Push((byte)(ret >> 8));
                Push((byte)(ret & 0xFF));
                _pc = target;
                break;
            }
            case 0x60: _pc = (ushort)((Pop() | (Pop() << 8)) + 1); break;
            case 0x40: _p = (byte)((Pop() & ~FlagB) | FlagU); _pc = (ushort)(Pop() | (Pop() << 8)); break;
            case 0x90: Branch(!GetFlag(FlagC)); break;
            case 0xB0: Branch(GetFlag(FlagC)); break;
            case 0xF0: Branch(GetFlag(FlagZ)); break;
            case 0xD0: Branch(!GetFlag(FlagZ)); break;
            case 0x30: Branch(GetFlag(FlagN)); break;
            case 0x10: Branch(!GetFlag(FlagN)); break;
            case 0x50: Branch(!GetFlag(FlagV)); break;
            case 0x70: Branch(GetFlag(FlagV)); break;
            // Flags & NOP & BRK
            case 0x18: SetFlag(FlagC, false); break;
            case 0x38: SetFlag(FlagC, true); break;
            case 0x58: SetFlag(FlagI, false); break;
            case 0x78: SetFlag(FlagI, true); break;
            case 0xB8: SetFlag(FlagV, false); break;
            case 0xD8: SetFlag(FlagD, false); break;
            case 0xF8: SetFlag(FlagD, true); break;
            case 0xEA: break;
            case 0x00: return false;
            default: return false;
        }
        return true;
    }
}
