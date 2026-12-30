//! Cycle-accurate MOS 6510 CPU core with all 151 official and stable undocumented opcodes.

pub trait CpuBus {
    fn read(&mut self, addr: u16) -> u8;
    fn write(&mut self, addr: u16, val: u8);
}

pub const FLAG_C: u8 = 0x01;
pub const FLAG_Z: u8 = 0x02;
pub const FLAG_I: u8 = 0x04;
pub const FLAG_D: u8 = 0x08;
pub const FLAG_B: u8 = 0x10;
pub const FLAG_U: u8 = 0x20;
pub const FLAG_V: u8 = 0x40;
pub const FLAG_N: u8 = 0x80;

#[derive(Clone, Debug)]
pub struct Cpu6510 {
    pub a: u8,
    pub x: u8,
    pub y: u8,
    pub sp: u8,
    pub p: u8,
    pub pc: u16,
    pub jammed: bool,
    pub irq_pending: bool,
    pub nmi_pending: bool,
}

impl Default for Cpu6510 {
    fn default() -> Self {
        Self::new()
    }
}

impl Cpu6510 {
    pub fn new() -> Self {
        Self {
            a: 0,
            x: 0,
            y: 0,
            sp: 0xFD,
            p: FLAG_U | FLAG_I,
            pc: 0,
            jammed: false,
            irq_pending: false,
            nmi_pending: false,
        }
    }

    #[inline]
    fn flag(&self, f: u8) -> bool {
        (self.p & f) != 0
    }

    #[inline]
    fn set_flag(&mut self, f: u8, on: bool) {
        if on {
            self.p |= f;
        } else {
            self.p &= !f;
        }
    }

    #[inline]
    fn set_nz(&mut self, v: u8) -> u8 {
        self.set_flag(FLAG_Z, v == 0);
        self.set_flag(FLAG_N, (v & 0x80) != 0);
        v
    }

    #[inline]
    fn push(&mut self, bus: &mut impl CpuBus, v: u8) {
        bus.write(0x0100 | self.sp as u16, v);
        self.sp = self.sp.wrapping_sub(1);
    }

    #[inline]
    fn pop(&mut self, bus: &mut impl CpuBus) -> u8 {
        self.sp = self.sp.wrapping_add(1);
        bus.read(0x0100 | self.sp as u16)
    }

    #[inline]
    pub fn push_u16(&mut self, bus: &mut impl CpuBus, v: u16) {
        self.push(bus, (v >> 8) as u8);
        self.push(bus, v as u8);
    }

    #[inline]
    fn fetch(&mut self, bus: &mut impl CpuBus) -> u8 {
        let v = bus.read(self.pc);
        self.pc = self.pc.wrapping_add(1);
        v
    }

    #[inline]
    fn fetch16(&mut self, bus: &mut impl CpuBus) -> u16 {
        let lo = self.fetch(bus) as u16;
        let hi = self.fetch(bus) as u16;
        lo | (hi << 8)
    }

    #[inline]
    fn read16_zp(&self, bus: &mut impl CpuBus, zp: u8) -> u16 {
        let lo = bus.read(zp as u16) as u16;
        let hi = bus.read(zp.wrapping_add(1) as u16) as u16;
        lo | (hi << 8)
    }

    #[inline]
    fn read16_bug(&self, bus: &mut impl CpuBus, addr: u16) -> u16 {
        let lo = bus.read(addr) as u16;
        let hi_addr = (addr & 0xFF00) | (addr.wrapping_add(1) & 0x00FF);
        let hi = bus.read(hi_addr) as u16;
        lo | (hi << 8)
    }

    #[inline]
    fn addr_zpx(&mut self, bus: &mut impl CpuBus) -> u16 {
        self.fetch(bus).wrapping_add(self.x) as u16
    }

    #[inline]
    fn addr_zpy(&mut self, bus: &mut impl CpuBus) -> u16 {
        self.fetch(bus).wrapping_add(self.y) as u16
    }

    #[inline]
    fn addr_abx(&mut self, bus: &mut impl CpuBus) -> (u16, bool) {
        let base = self.fetch16(bus);
        let addr = base.wrapping_add(self.x as u16);
        (addr, (base & 0xFF00) != (addr & 0xFF00))
    }

    #[inline]
    fn addr_aby(&mut self, bus: &mut impl CpuBus) -> (u16, bool) {
        let base = self.fetch16(bus);
        let addr = base.wrapping_add(self.y as u16);
        (addr, (base & 0xFF00) != (addr & 0xFF00))
    }

    #[inline]
    fn addr_izx(&mut self, bus: &mut impl CpuBus) -> u16 {
        let zp = self.fetch(bus).wrapping_add(self.x);
        self.read16_zp(bus, zp)
    }

    #[inline]
    fn addr_izy(&mut self, bus: &mut impl CpuBus) -> (u16, bool) {
        let zp = self.fetch(bus);
        let base = self.read16_zp(bus, zp);
        let addr = base.wrapping_add(self.y as u16);
        (addr, (base & 0xFF00) != (addr & 0xFF00))
    }

    #[inline]
    fn branch(&mut self, bus: &mut impl CpuBus, cond: bool) -> u32 {
        let rel = self.fetch(bus) as i8;
        if !cond {
            return 2;
        }
        let old = self.pc;
        self.pc = self.pc.wrapping_add(rel as u16);
        if (old & 0xFF00) != (self.pc & 0xFF00) {
            4
        } else {
            3
        }
    }

    #[inline]
    fn cmp(&mut self, reg: u8, val: u8) {
        self.set_flag(FLAG_C, reg >= val);
        self.set_nz(reg.wrapping_sub(val));
    }

    fn adc(&mut self, val: u8) {
        let c = self.flag(FLAG_C) as i32;
        let a = self.a as i32;
        let v = val as i32;
        if self.flag(FLAG_D) {
            let mut lo = (a & 0x0F) + (v & 0x0F) + c;
            if lo > 9 {
                lo += 6;
            }
            let mut hi = (a >> 4) + (v >> 4) + i32::from(lo > 0x0F);
            self.set_flag(FLAG_Z, ((a + v + c) & 0xFF) == 0);
            self.set_flag(FLAG_N, (hi & 0x08) != 0);
            self.set_flag(FLAG_V, ((!(a ^ v) & (a ^ (hi << 4))) & 0x80) != 0);
            if hi > 9 {
                hi += 6;
            }
            self.set_flag(FLAG_C, hi > 0x0F);
            self.a = (((hi & 0x0F) << 4) | (lo & 0x0F)) as u8;
        } else {
            let sum = a + v + c;
            self.set_flag(FLAG_C, sum > 0xFF);
            self.set_flag(FLAG_V, ((!(a ^ v) & (a ^ sum)) & 0x80) != 0);
            self.a = self.set_nz(sum as u8);
        }
    }

    fn sbc(&mut self, val: u8) {
        if self.flag(FLAG_D) {
            let c = (!self.flag(FLAG_C)) as i32;
            let a = self.a as i32;
            let v = val as i32;
            let mut lo = (a & 0x0F) - (v & 0x0F) - c;
            if lo < 0 {
                lo = ((lo - 6) & 0x0F) - 0x10;
            }
            let mut hi = (a >> 4) - (v >> 4) - i32::from(lo < 0);
            let bin = a - v - c;
            self.set_flag(FLAG_C, bin >= 0);
            self.set_flag(FLAG_Z, (bin & 0xFF) == 0);
            self.set_flag(FLAG_N, (bin & 0x80) != 0);
            self.set_flag(FLAG_V, (((a ^ v) & (a ^ bin)) & 0x80) != 0);
            if hi < 0 {
                hi -= 6;
            }
            self.a = (((hi & 0x0F) << 4) | (lo & 0x0F)) as u8;
        } else {
            self.adc(!val);
        }
    }

    #[inline]
    fn asl(&mut self, v: u8) -> u8 {
        self.set_flag(FLAG_C, (v & 0x80) != 0);
        self.set_nz(v << 1)
    }

    #[inline]
    fn lsr(&mut self, v: u8) -> u8 {
        self.set_flag(FLAG_C, (v & 0x01) != 0);
        self.set_nz(v >> 1)
    }

    #[inline]
    fn rol(&mut self, v: u8) -> u8 {
        let c = self.flag(FLAG_C) as u8;
        self.set_flag(FLAG_C, (v & 0x80) != 0);
        self.set_nz((v << 1) | c)
    }

    #[inline]
    fn ror(&mut self, v: u8) -> u8 {
        let c = if self.flag(FLAG_C) { 0x80 } else { 0 };
        self.set_flag(FLAG_C, (v & 0x01) != 0);
        self.set_nz((v >> 1) | c)
    }

    #[inline]
    fn rmw(&mut self, bus: &mut impl CpuBus, addr: u16, f: impl FnOnce(&mut Self, u8) -> u8) {
        let old = bus.read(addr);
        // Hardware 6502 dummy write before writing the modified value (required for VIC IRQ acks).
        bus.write(addr, old);
        let new = f(self, old);
        bus.write(addr, new);
    }

    #[inline]
    fn service_interrupt(&mut self, bus: &mut impl CpuBus, vector: u16) -> u32 {
        self.push_u16(bus, self.pc);
        self.push(bus, (self.p & !FLAG_B) | FLAG_U);
        self.set_flag(FLAG_I, true);
        self.pc = self.read16_bug(bus, vector);
        7
    }

    /// Executes a single instruction (or pending NMI/IRQ) and returns its cycle count.
    pub fn step(&mut self, bus: &mut impl CpuBus) -> u32 {
        if self.jammed {
            return 2;
        }
        if self.nmi_pending {
            self.nmi_pending = false;
            return self.service_interrupt(bus, 0xFFFA);
        }
        if self.irq_pending && !self.flag(FLAG_I) {
            return self.service_interrupt(bus, 0xFFFE);
        }

        let op = self.fetch(bus);
        match op {
            // --- LDA ---
            0xA9 => { let v = self.fetch(bus); self.a = self.set_nz(v); 2 }
            0xA5 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.a = self.set_nz(v); 3 }
            0xB5 => { let a = self.addr_zpx(bus); let v = bus.read(a); self.a = self.set_nz(v); 4 }
            0xAD => { let a = self.fetch16(bus); let v = bus.read(a); self.a = self.set_nz(v); 4 }
            0xBD => { let (a, x) = self.addr_abx(bus); let v = bus.read(a); self.a = self.set_nz(v); 4 + x as u32 }
            0xB9 => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.a = self.set_nz(v); 4 + x as u32 }
            0xA1 => { let a = self.addr_izx(bus); let v = bus.read(a); self.a = self.set_nz(v); 6 }
            0xB1 => { let (a, x) = self.addr_izy(bus); let v = bus.read(a); self.a = self.set_nz(v); 5 + x as u32 }

            // --- LDX ---
            0xA2 => { let v = self.fetch(bus); self.x = self.set_nz(v); 2 }
            0xA6 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.x = self.set_nz(v); 3 }
            0xB6 => { let a = self.addr_zpy(bus); let v = bus.read(a); self.x = self.set_nz(v); 4 }
            0xAE => { let a = self.fetch16(bus); let v = bus.read(a); self.x = self.set_nz(v); 4 }
            0xBE => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.x = self.set_nz(v); 4 + x as u32 }

            // --- LDY ---
            0xA0 => { let v = self.fetch(bus); self.y = self.set_nz(v); 2 }
            0xA4 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.y = self.set_nz(v); 3 }
            0xB4 => { let a = self.addr_zpx(bus); let v = bus.read(a); self.y = self.set_nz(v); 4 }
            0xAC => { let a = self.fetch16(bus); let v = bus.read(a); self.y = self.set_nz(v); 4 }
            0xBC => { let (a, x) = self.addr_abx(bus); let v = bus.read(a); self.y = self.set_nz(v); 4 + x as u32 }

            // --- STA ---
            0x85 => { let a = self.fetch(bus) as u16; bus.write(a, self.a); 3 }
            0x95 => { let a = self.addr_zpx(bus); bus.write(a, self.a); 4 }
            0x8D => { let a = self.fetch16(bus); bus.write(a, self.a); 4 }
            0x9D => { let (a, _) = self.addr_abx(bus); bus.write(a, self.a); 5 }
            0x99 => { let (a, _) = self.addr_aby(bus); bus.write(a, self.a); 5 }
            0x81 => { let a = self.addr_izx(bus); bus.write(a, self.a); 6 }
            0x91 => { let (a, _) = self.addr_izy(bus); bus.write(a, self.a); 6 }

            // --- STX ---
            0x86 => { let a = self.fetch(bus) as u16; bus.write(a, self.x); 3 }
            0x96 => { let a = self.addr_zpy(bus); bus.write(a, self.x); 4 }
            0x8E => { let a = self.fetch16(bus); bus.write(a, self.x); 4 }

            // --- STY ---
            0x84 => { let a = self.fetch(bus) as u16; bus.write(a, self.y); 3 }
            0x94 => { let a = self.addr_zpx(bus); bus.write(a, self.y); 4 }
            0x8C => { let a = self.fetch16(bus); bus.write(a, self.y); 4 }

            // --- Transfers ---
            0xAA => { self.x = self.set_nz(self.a); 2 }
            0x8A => { self.a = self.set_nz(self.x); 2 }
            0xA8 => { self.y = self.set_nz(self.a); 2 }
            0x98 => { self.a = self.set_nz(self.y); 2 }
            0xBA => { self.x = self.set_nz(self.sp); 2 }
            0x9A => { self.sp = self.x; 2 }

            // --- Stack ---
            0x48 => { self.push(bus, self.a); 3 }
            0x68 => { let v = self.pop(bus); self.a = self.set_nz(v); 4 }
            0x08 => { self.push(bus, self.p | FLAG_B | FLAG_U); 3 }
            0x28 => { self.p = (self.pop(bus) & !FLAG_B) | FLAG_U; 4 }

            // --- AND / ORA / EOR / BIT ---
            0x29 => { let v = self.fetch(bus); self.a = self.set_nz(self.a & v); 2 }
            0x25 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.a = self.set_nz(self.a & v); 3 }
            0x35 => { let a = self.addr_zpx(bus); let v = bus.read(a); self.a = self.set_nz(self.a & v); 4 }
            0x2D => { let a = self.fetch16(bus); let v = bus.read(a); self.a = self.set_nz(self.a & v); 4 }
            0x3D => { let (a, x) = self.addr_abx(bus); let v = bus.read(a); self.a = self.set_nz(self.a & v); 4 + x as u32 }
            0x39 => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.a = self.set_nz(self.a & v); 4 + x as u32 }
            0x21 => { let a = self.addr_izx(bus); let v = bus.read(a); self.a = self.set_nz(self.a & v); 6 }
            0x31 => { let (a, x) = self.addr_izy(bus); let v = bus.read(a); self.a = self.set_nz(self.a & v); 5 + x as u32 }

            0x09 => { let v = self.fetch(bus); self.a = self.set_nz(self.a | v); 2 }
            0x05 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.a = self.set_nz(self.a | v); 3 }
            0x15 => { let a = self.addr_zpx(bus); let v = bus.read(a); self.a = self.set_nz(self.a | v); 4 }
            0x0D => { let a = self.fetch16(bus); let v = bus.read(a); self.a = self.set_nz(self.a | v); 4 }
            0x1D => { let (a, x) = self.addr_abx(bus); let v = bus.read(a); self.a = self.set_nz(self.a | v); 4 + x as u32 }
            0x19 => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.a = self.set_nz(self.a | v); 4 + x as u32 }
            0x01 => { let a = self.addr_izx(bus); let v = bus.read(a); self.a = self.set_nz(self.a | v); 6 }
            0x11 => { let (a, x) = self.addr_izy(bus); let v = bus.read(a); self.a = self.set_nz(self.a | v); 5 + x as u32 }

            0x49 => { let v = self.fetch(bus); self.a = self.set_nz(self.a ^ v); 2 }
            0x45 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.a = self.set_nz(self.a ^ v); 3 }
            0x55 => { let a = self.addr_zpx(bus); let v = bus.read(a); self.a = self.set_nz(self.a ^ v); 4 }
            0x4D => { let a = self.fetch16(bus); let v = bus.read(a); self.a = self.set_nz(self.a ^ v); 4 }
            0x5D => { let (a, x) = self.addr_abx(bus); let v = bus.read(a); self.a = self.set_nz(self.a ^ v); 4 + x as u32 }
            0x59 => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.a = self.set_nz(self.a ^ v); 4 + x as u32 }
            0x41 => { let a = self.addr_izx(bus); let v = bus.read(a); self.a = self.set_nz(self.a ^ v); 6 }
            0x51 => { let (a, x) = self.addr_izy(bus); let v = bus.read(a); self.a = self.set_nz(self.a ^ v); 5 + x as u32 }

            0x24 => {
                let a = self.fetch(bus) as u16;
                let v = bus.read(a);
                self.set_flag(FLAG_Z, (self.a & v) == 0);
                self.set_flag(FLAG_V, (v & 0x40) != 0);
                self.set_flag(FLAG_N, (v & 0x80) != 0);
                3
            }
            0x2C => {
                let a = self.fetch16(bus);
                let v = bus.read(a);
                self.set_flag(FLAG_Z, (self.a & v) == 0);
                self.set_flag(FLAG_V, (v & 0x40) != 0);
                self.set_flag(FLAG_N, (v & 0x80) != 0);
                4
            }

            // --- ADC / SBC ---
            0x69 => { let v = self.fetch(bus); self.adc(v); 2 }
            0x65 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.adc(v); 3 }
            0x75 => { let a = self.addr_zpx(bus); let v = bus.read(a); self.adc(v); 4 }
            0x6D => { let a = self.fetch16(bus); let v = bus.read(a); self.adc(v); 4 }
            0x7D => { let (a, x) = self.addr_abx(bus); let v = bus.read(a); self.adc(v); 4 + x as u32 }
            0x79 => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.adc(v); 4 + x as u32 }
            0x61 => { let a = self.addr_izx(bus); let v = bus.read(a); self.adc(v); 6 }
            0x71 => { let (a, x) = self.addr_izy(bus); let v = bus.read(a); self.adc(v); 5 + x as u32 }

            0xE9 | 0xEB => { let v = self.fetch(bus); self.sbc(v); 2 }
            0xE5 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.sbc(v); 3 }
            0xF5 => { let a = self.addr_zpx(bus); let v = bus.read(a); self.sbc(v); 4 }
            0xED => { let a = self.fetch16(bus); let v = bus.read(a); self.sbc(v); 4 }
            0xFD => { let (a, x) = self.addr_abx(bus); let v = bus.read(a); self.sbc(v); 4 + x as u32 }
            0xF9 => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.sbc(v); 4 + x as u32 }
            0xE1 => { let a = self.addr_izx(bus); let v = bus.read(a); self.sbc(v); 6 }
            0xF1 => { let (a, x) = self.addr_izy(bus); let v = bus.read(a); self.sbc(v); 5 + x as u32 }

            // --- CMP / CPX / CPY ---
            0xC9 => { let v = self.fetch(bus); self.cmp(self.a, v); 2 }
            0xC5 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.cmp(self.a, v); 3 }
            0xD5 => { let a = self.addr_zpx(bus); let v = bus.read(a); self.cmp(self.a, v); 4 }
            0xCD => { let a = self.fetch16(bus); let v = bus.read(a); self.cmp(self.a, v); 4 }
            0xDD => { let (a, x) = self.addr_abx(bus); let v = bus.read(a); self.cmp(self.a, v); 4 + x as u32 }
            0xD9 => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.cmp(self.a, v); 4 + x as u32 }
            0xC1 => { let a = self.addr_izx(bus); let v = bus.read(a); self.cmp(self.a, v); 6 }
            0xD1 => { let (a, x) = self.addr_izy(bus); let v = bus.read(a); self.cmp(self.a, v); 5 + x as u32 }

            0xE0 => { let v = self.fetch(bus); self.cmp(self.x, v); 2 }
            0xE4 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.cmp(self.x, v); 3 }
            0xEC => { let a = self.fetch16(bus); let v = bus.read(a); self.cmp(self.x, v); 4 }

            0xC0 => { let v = self.fetch(bus); self.cmp(self.y, v); 2 }
            0xC4 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.cmp(self.y, v); 3 }
            0xCC => { let a = self.fetch16(bus); let v = bus.read(a); self.cmp(self.y, v); 4 }

            // --- INC / DEC ---
            0xE6 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, |c, v| c.set_nz(v.wrapping_add(1))); 5 }
            0xF6 => { let a = self.addr_zpx(bus); self.rmw(bus, a, |c, v| c.set_nz(v.wrapping_add(1))); 6 }
            0xEE => { let a = self.fetch16(bus); self.rmw(bus, a, |c, v| c.set_nz(v.wrapping_add(1))); 6 }
            0xFE => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, |c, v| c.set_nz(v.wrapping_add(1))); 7 }
            0xC6 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, |c, v| c.set_nz(v.wrapping_sub(1))); 5 }
            0xD6 => { let a = self.addr_zpx(bus); self.rmw(bus, a, |c, v| c.set_nz(v.wrapping_sub(1))); 6 }
            0xCE => { let a = self.fetch16(bus); self.rmw(bus, a, |c, v| c.set_nz(v.wrapping_sub(1))); 6 }
            0xDE => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, |c, v| c.set_nz(v.wrapping_sub(1))); 7 }
            0xE8 => { self.x = self.set_nz(self.x.wrapping_add(1)); 2 }
            0xCA => { self.x = self.set_nz(self.x.wrapping_sub(1)); 2 }
            0xC8 => { self.y = self.set_nz(self.y.wrapping_add(1)); 2 }
            0x88 => { self.y = self.set_nz(self.y.wrapping_sub(1)); 2 }

            // --- Shifts ---
            0x0A => { self.a = self.asl(self.a); 2 }
            0x06 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, Self::asl); 5 }
            0x16 => { let a = self.addr_zpx(bus); self.rmw(bus, a, Self::asl); 6 }
            0x0E => { let a = self.fetch16(bus); self.rmw(bus, a, Self::asl); 6 }
            0x1E => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, Self::asl); 7 }

            0x4A => { self.a = self.lsr(self.a); 2 }
            0x46 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, Self::lsr); 5 }
            0x56 => { let a = self.addr_zpx(bus); self.rmw(bus, a, Self::lsr); 6 }
            0x4E => { let a = self.fetch16(bus); self.rmw(bus, a, Self::lsr); 6 }
            0x5E => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, Self::lsr); 7 }

            0x2A => { self.a = self.rol(self.a); 2 }
            0x26 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, Self::rol); 5 }
            0x36 => { let a = self.addr_zpx(bus); self.rmw(bus, a, Self::rol); 6 }
            0x2E => { let a = self.fetch16(bus); self.rmw(bus, a, Self::rol); 6 }
            0x3E => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, Self::rol); 7 }

            0x6A => { self.a = self.ror(self.a); 2 }
            0x66 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, Self::ror); 5 }
            0x76 => { let a = self.addr_zpx(bus); self.rmw(bus, a, Self::ror); 6 }
            0x6E => { let a = self.fetch16(bus); self.rmw(bus, a, Self::ror); 6 }
            0x7E => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, Self::ror); 7 }

            // --- Jumps / Subroutines / Interrupts ---
            0x4C => { self.pc = self.fetch16(bus); 3 }
            0x6C => { let ptr = self.fetch16(bus); self.pc = self.read16_bug(bus, ptr); 5 }
            0x20 => { let target = self.fetch16(bus); let ret = self.pc.wrapping_sub(1); self.push_u16(bus, ret); self.pc = target; 6 }
            0x60 => { let lo = self.pop(bus) as u16; let hi = self.pop(bus) as u16; self.pc = (lo | (hi << 8)).wrapping_add(1); 6 }
            0x40 => {
                self.p = (self.pop(bus) & !FLAG_B) | FLAG_U;
                let lo = self.pop(bus) as u16;
                let hi = self.pop(bus) as u16;
                self.pc = lo | (hi << 8);
                6
            }
            0x00 => {
                self.pc = self.pc.wrapping_add(1);
                self.push_u16(bus, self.pc);
                self.push(bus, self.p | FLAG_B | FLAG_U);
                self.set_flag(FLAG_I, true);
                self.pc = self.read16_bug(bus, 0xFFFE);
                7
            }

            // --- Branches ---
            0x10 => self.branch(bus, !self.flag(FLAG_N)),
            0x30 => self.branch(bus, self.flag(FLAG_N)),
            0x50 => self.branch(bus, !self.flag(FLAG_V)),
            0x70 => self.branch(bus, self.flag(FLAG_V)),
            0x90 => self.branch(bus, !self.flag(FLAG_C)),
            0xB0 => self.branch(bus, self.flag(FLAG_C)),
            0xD0 => self.branch(bus, !self.flag(FLAG_Z)),
            0xF0 => self.branch(bus, self.flag(FLAG_Z)),

            // --- Flag controls ---
            0x18 => { self.set_flag(FLAG_C, false); 2 }
            0x38 => { self.set_flag(FLAG_C, true); 2 }
            0x58 => { self.set_flag(FLAG_I, false); 2 }
            0x78 => { self.set_flag(FLAG_I, true); 2 }
            0xB8 => { self.set_flag(FLAG_V, false); 2 }
            0xD8 => { self.set_flag(FLAG_D, false); 2 }
            0xF8 => { self.set_flag(FLAG_D, true); 2 }

            // --- NOPs (official + undocumented 1/2/3-byte) ---
            0xEA | 0x1A | 0x3A | 0x5A | 0x7A | 0xDA | 0xFA => 2,
            0x80 | 0x82 | 0x89 | 0xC2 | 0xE2 => { let _ = self.fetch(bus); 2 }
            0x04 | 0x44 | 0x64 => { let _ = self.fetch(bus); 3 }
            0x14 | 0x34 | 0x54 | 0x74 | 0xD4 | 0xF4 => { let _ = self.fetch(bus); 4 }
            0x0C => { let _ = self.fetch16(bus); 4 }
            0x1C | 0x3C | 0x5C | 0x7C | 0xDC | 0xFC => { let (_, x) = self.addr_abx(bus); 4 + x as u32 }

            // --- Undocumented: LAX ---
            0xA7 => { let a = self.fetch(bus) as u16; let v = bus.read(a); self.a = self.set_nz(v); self.x = v; 3 }
            0xB7 => { let a = self.addr_zpy(bus); let v = bus.read(a); self.a = self.set_nz(v); self.x = v; 4 }
            0xAF => { let a = self.fetch16(bus); let v = bus.read(a); self.a = self.set_nz(v); self.x = v; 4 }
            0xBF => { let (a, x) = self.addr_aby(bus); let v = bus.read(a); self.a = self.set_nz(v); self.x = v; 4 + x as u32 }
            0xA3 => { let a = self.addr_izx(bus); let v = bus.read(a); self.a = self.set_nz(v); self.x = v; 6 }
            0xB3 => { let (a, x) = self.addr_izy(bus); let v = bus.read(a); self.a = self.set_nz(v); self.x = v; 5 + x as u32 }
            0xAB => { let v = self.fetch(bus); let r = self.set_nz(v); self.a = r; self.x = r; 2 }

            // --- Undocumented: SAX ---
            0x87 => { let a = self.fetch(bus) as u16; bus.write(a, self.a & self.x); 3 }
            0x97 => { let a = self.addr_zpy(bus); bus.write(a, self.a & self.x); 4 }
            0x8F => { let a = self.fetch16(bus); bus.write(a, self.a & self.x); 4 }
            0x83 => { let a = self.addr_izx(bus); bus.write(a, self.a & self.x); 6 }

            // --- Undocumented: DCP (DEC + CMP) ---
            0xC7 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, |c, v| { let r = v.wrapping_sub(1); c.cmp(c.a, r); r }); 5 }
            0xD7 => { let a = self.addr_zpx(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_sub(1); c.cmp(c.a, r); r }); 6 }
            0xCF => { let a = self.fetch16(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_sub(1); c.cmp(c.a, r); r }); 6 }
            0xDF => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_sub(1); c.cmp(c.a, r); r }); 7 }
            0xDB => { let (a, _) = self.addr_aby(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_sub(1); c.cmp(c.a, r); r }); 7 }
            0xC3 => { let a = self.addr_izx(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_sub(1); c.cmp(c.a, r); r }); 8 }
            0xD3 => { let (a, _) = self.addr_izy(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_sub(1); c.cmp(c.a, r); r }); 8 }

            // --- Undocumented: ISC / ISB (INC + SBC) ---
            0xE7 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, |c, v| { let r = v.wrapping_add(1); c.sbc(r); r }); 5 }
            0xF7 => { let a = self.addr_zpx(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_add(1); c.sbc(r); r }); 6 }
            0xEF => { let a = self.fetch16(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_add(1); c.sbc(r); r }); 6 }
            0xFF => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_add(1); c.sbc(r); r }); 7 }
            0xFB => { let (a, _) = self.addr_aby(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_add(1); c.sbc(r); r }); 7 }
            0xE3 => { let a = self.addr_izx(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_add(1); c.sbc(r); r }); 8 }
            0xF3 => { let (a, _) = self.addr_izy(bus); self.rmw(bus, a, |c, v| { let r = v.wrapping_add(1); c.sbc(r); r }); 8 }

            // --- Undocumented: SLO (ASL + ORA) ---
            0x07 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, |c, v| { let r = c.asl(v); c.a = c.set_nz(c.a | r); r }); 5 }
            0x17 => { let a = self.addr_zpx(bus); self.rmw(bus, a, |c, v| { let r = c.asl(v); c.a = c.set_nz(c.a | r); r }); 6 }
            0x0F => { let a = self.fetch16(bus); self.rmw(bus, a, |c, v| { let r = c.asl(v); c.a = c.set_nz(c.a | r); r }); 6 }
            0x1F => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, |c, v| { let r = c.asl(v); c.a = c.set_nz(c.a | r); r }); 7 }
            0x1B => { let (a, _) = self.addr_aby(bus); self.rmw(bus, a, |c, v| { let r = c.asl(v); c.a = c.set_nz(c.a | r); r }); 7 }
            0x03 => { let a = self.addr_izx(bus); self.rmw(bus, a, |c, v| { let r = c.asl(v); c.a = c.set_nz(c.a | r); r }); 8 }
            0x13 => { let (a, _) = self.addr_izy(bus); self.rmw(bus, a, |c, v| { let r = c.asl(v); c.a = c.set_nz(c.a | r); r }); 8 }

            // --- Undocumented: RLA (ROL + AND) ---
            0x27 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, |c, v| { let r = c.rol(v); c.a = c.set_nz(c.a & r); r }); 5 }
            0x37 => { let a = self.addr_zpx(bus); self.rmw(bus, a, |c, v| { let r = c.rol(v); c.a = c.set_nz(c.a & r); r }); 6 }
            0x2F => { let a = self.fetch16(bus); self.rmw(bus, a, |c, v| { let r = c.rol(v); c.a = c.set_nz(c.a & r); r }); 6 }
            0x3F => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, |c, v| { let r = c.rol(v); c.a = c.set_nz(c.a & r); r }); 7 }
            0x3B => { let (a, _) = self.addr_aby(bus); self.rmw(bus, a, |c, v| { let r = c.rol(v); c.a = c.set_nz(c.a & r); r }); 7 }
            0x23 => { let a = self.addr_izx(bus); self.rmw(bus, a, |c, v| { let r = c.rol(v); c.a = c.set_nz(c.a & r); r }); 8 }
            0x33 => { let (a, _) = self.addr_izy(bus); self.rmw(bus, a, |c, v| { let r = c.rol(v); c.a = c.set_nz(c.a & r); r }); 8 }

            // --- Undocumented: SRE (LSR + EOR) ---
            0x47 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, |c, v| { let r = c.lsr(v); c.a = c.set_nz(c.a ^ r); r }); 5 }
            0x57 => { let a = self.addr_zpx(bus); self.rmw(bus, a, |c, v| { let r = c.lsr(v); c.a = c.set_nz(c.a ^ r); r }); 6 }
            0x4F => { let a = self.fetch16(bus); self.rmw(bus, a, |c, v| { let r = c.lsr(v); c.a = c.set_nz(c.a ^ r); r }); 6 }
            0x5F => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, |c, v| { let r = c.lsr(v); c.a = c.set_nz(c.a ^ r); r }); 7 }
            0x5B => { let (a, _) = self.addr_aby(bus); self.rmw(bus, a, |c, v| { let r = c.lsr(v); c.a = c.set_nz(c.a ^ r); r }); 7 }
            0x43 => { let a = self.addr_izx(bus); self.rmw(bus, a, |c, v| { let r = c.lsr(v); c.a = c.set_nz(c.a ^ r); r }); 8 }
            0x53 => { let (a, _) = self.addr_izy(bus); self.rmw(bus, a, |c, v| { let r = c.lsr(v); c.a = c.set_nz(c.a ^ r); r }); 8 }

            // --- Undocumented: RRA (ROR + ADC) ---
            0x67 => { let a = self.fetch(bus) as u16; self.rmw(bus, a, |c, v| { let r = c.ror(v); c.adc(r); r }); 5 }
            0x77 => { let a = self.addr_zpx(bus); self.rmw(bus, a, |c, v| { let r = c.ror(v); c.adc(r); r }); 6 }
            0x6F => { let a = self.fetch16(bus); self.rmw(bus, a, |c, v| { let r = c.ror(v); c.adc(r); r }); 6 }
            0x7F => { let (a, _) = self.addr_abx(bus); self.rmw(bus, a, |c, v| { let r = c.ror(v); c.adc(r); r }); 7 }
            0x7B => { let (a, _) = self.addr_aby(bus); self.rmw(bus, a, |c, v| { let r = c.ror(v); c.adc(r); r }); 7 }
            0x63 => { let a = self.addr_izx(bus); self.rmw(bus, a, |c, v| { let r = c.ror(v); c.adc(r); r }); 8 }
            0x73 => { let (a, _) = self.addr_izy(bus); self.rmw(bus, a, |c, v| { let r = c.ror(v); c.adc(r); r }); 8 }

            // --- Undocumented: ANC / ALR / ARR / SBX / LAS / SHA / SHX / SHY / TAS / ANE ---
            0x0B | 0x2B => { let v = self.fetch(bus); self.a = self.set_nz(self.a & v); let n = self.flag(FLAG_N); self.set_flag(FLAG_C, n); 2 }
            0x4B => { let v = self.fetch(bus); self.a = self.lsr(self.a & v); 2 }
            0x6B => {
                let v = self.fetch(bus);
                let tmp = self.a & v;
                let r = self.ror(tmp);
                self.a = r;
                self.set_flag(FLAG_C, (r & 0x40) != 0);
                self.set_flag(FLAG_V, (((r >> 6) ^ (r >> 5)) & 1) != 0);
                2
            }
            0xCB => {
                let v = self.fetch(bus);
                let ax = self.a & self.x;
                self.set_flag(FLAG_C, ax >= v);
                self.x = self.set_nz(ax.wrapping_sub(v));
                2
            }
            0xBB => {
                let (a, x) = self.addr_aby(bus);
                let r = bus.read(a) & self.sp;
                self.a = r; self.x = r; self.sp = r;
                self.set_nz(r);
                4 + x as u32
            }
            0x8B => { let v = self.fetch(bus); self.a = self.set_nz(self.a & self.x & v); 2 }
            0x93 => { let (a, _) = self.addr_izy(bus); bus.write(a, self.a & self.x & ((a >> 8) as u8).wrapping_add(1)); 6 }
            0x9F => { let (a, _) = self.addr_aby(bus); bus.write(a, self.a & self.x & ((a >> 8) as u8).wrapping_add(1)); 5 }
            0x9E => { let (a, _) = self.addr_aby(bus); bus.write(a, self.x & ((a >> 8) as u8).wrapping_add(1)); 5 }
            0x9C => { let (a, _) = self.addr_abx(bus); bus.write(a, self.y & ((a >> 8) as u8).wrapping_add(1)); 5 }
            0x9B => { let (a, _) = self.addr_aby(bus); self.sp = self.a & self.x; bus.write(a, self.sp & ((a >> 8) as u8).wrapping_add(1)); 5 }

            // --- JAM / KIL ---
            _ => { self.jammed = true; 2 }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct TestBus {
        mem: [u8; 65536],
        writes: Vec<(u16, u8)>,
    }

    impl TestBus {
        fn new() -> Self {
            Self { mem: [0; 65536], writes: Vec::new() }
        }
    }

    impl CpuBus for TestBus {
        fn read(&mut self, addr: u16) -> u8 {
            self.mem[addr as usize]
        }
        fn write(&mut self, addr: u16, val: u8) {
            self.writes.push((addr, val));
            self.mem[addr as usize] = val;
        }
    }

    #[test]
    fn bcd_arithmetic_and_jmp_indirect_wrap() {
        let mut cpu = Cpu6510::new();
        let mut bus = TestBus::new();
        // SED; LDA #$19; CLC; ADC #$25 (= $44); SEC; SBC #$05 (= $39)
        let code = [0xF8, 0xA9, 0x19, 0x18, 0x69, 0x25, 0x38, 0xE9, 0x05];
        bus.mem[0x1000..0x1000 + code.len()].copy_from_slice(&code);
        cpu.pc = 0x1000;
        for _ in 0..4 { cpu.step(&mut bus); }
        assert_eq!(cpu.a, 0x44);
        cpu.step(&mut bus); // SEC
        cpu.step(&mut bus); // SBC #$05
        assert_eq!(cpu.a, 0x39);

        // JMP ($12FF) wraps to $1200 for high byte
        bus.mem[0x12FF] = 0x34;
        bus.mem[0x1200] = 0x56;
        bus.mem[0x1201] = 0x99;
        bus.mem[0x2000..0x2003].copy_from_slice(&[0x6C, 0xFF, 0x12]);
        cpu.pc = 0x2000;
        assert_eq!(cpu.step(&mut bus), 5);
        assert_eq!(cpu.pc, 0x5634);
    }

    #[test]
    fn illegal_opcodes_and_rmw_dummy_write() {
        let mut cpu = Cpu6510::new();
        let mut bus = TestBus::new();
        bus.mem[0x0040] = 0x10;
        // LAX $40; DCP $40; SBX #$05
        let code = [0xA7, 0x40, 0xC7, 0x40, 0xCB, 0x05];
        bus.mem[0x1000..0x1000 + code.len()].copy_from_slice(&code);
        cpu.pc = 0x1000;
        assert_eq!(cpu.step(&mut bus), 3);
        assert_eq!((cpu.a, cpu.x), (0x10, 0x10));
        bus.writes.clear();
        assert_eq!(cpu.step(&mut bus), 5);
        assert_eq!(bus.writes, vec![(0x0040, 0x10), (0x0040, 0x0F)]);
        assert!(cpu.flag(FLAG_C));
        assert_eq!(cpu.step(&mut bus), 2);
        assert_eq!(cpu.x, 0x0B);
    }

    #[test]
    fn irq_dispatch_respects_i_flag() {
        let mut cpu = Cpu6510::new();
        let mut bus = TestBus::new();
        bus.mem[0xFFFE] = 0x00;
        bus.mem[0xFFFF] = 0x30;
        cpu.pc = 0x1000;
        cpu.irq_pending = true;
        cpu.p = FLAG_U | FLAG_I;
        bus.mem[0x1000] = 0xEA; // NOP
        assert_eq!(cpu.step(&mut bus), 2);
        assert_eq!(cpu.pc, 0x1001);
        cpu.p = FLAG_U;
        assert_eq!(cpu.step(&mut bus), 7);
        assert_eq!(cpu.pc, 0x3000);
        assert!(cpu.flag(FLAG_I));
    }
}
