//! Pure-Rust PSID v1–v4 and RSID v2–v4 parser with RFC 1321 MD5 (HVSC Songlengths.md5 v2).

use std::fmt;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SidFormat {
    Psid,
    Rsid,
}

impl SidFormat {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Psid => "psid",
            Self::Rsid => "rsid",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SidClock {
    Unknown,
    Pal,
    Ntsc,
    Both,
}

impl SidClock {
    fn from_bits(bits: u16) -> Self {
        match bits & 0x03 {
            1 => Self::Pal,
            2 => Self::Ntsc,
            3 => Self::Both,
            _ => Self::Unknown,
        }
    }

    pub fn is_ntsc_default(self) -> bool {
        matches!(self, Self::Ntsc)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SidModel {
    Unknown,
    Mos6581,
    Mos8580,
    Both,
}

impl SidModel {
    fn from_bits(bits: u16) -> Self {
        match bits & 0x03 {
            1 => Self::Mos6581,
            2 => Self::Mos8580,
            3 => Self::Both,
            _ => Self::Unknown,
        }
    }

    /// Defaults unknown / ambiguous models to MOS 6581 per HVSC convention.
    pub fn is_6581_default(self) -> bool {
        !matches!(self, Self::Mos8580)
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SidParseError {
    TooSmall,
    InvalidMagic,
    UnsupportedVersion(u16),
    InvalidDataOffset(u16),
    MusNotSupported,
    BasicRsidNotSupported,
    PayloadOutOfBounds,
}

impl fmt::Display for SidParseError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::TooSmall => write!(f, "SID file is too small."),
            Self::InvalidMagic => write!(f, "Invalid SID magic (expected PSID or RSID)."),
            Self::UnsupportedVersion(v) => write!(f, "Unsupported SID header version: v{v}."),
            Self::InvalidDataOffset(o) => write!(f, "Invalid SID data offset: 0x{o:04X}."),
            Self::MusNotSupported => write!(f, "Compute!'s MUS format is not supported."),
            Self::BasicRsidNotSupported => write!(f, "BASIC-based RSID files are not supported."),
            Self::PayloadOutOfBounds => write!(f, "SID payload is truncated or out of bounds."),
        }
    }
}

impl std::error::Error for SidParseError {}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ParsedSidHeader {
    pub format: SidFormat,
    pub version: u16,
    pub load_addr: u16,
    pub init_addr: u16,
    pub play_addr: u16,
    pub songs: u16,
    pub start_song: u16,
    pub speed_flags: u32,
    pub title: String,
    pub author: String,
    pub released: String,
    pub flags: u16,
    pub clock: SidClock,
    pub sid_models: [SidModel; 3],
    pub sid_addresses: [u16; 3],
    pub num_sids: usize,
    pub start_page: u8,
    pub page_length: u8,
    pub md5: String,
    pub payload: Vec<u8>,
}

impl ParsedSidHeader {
    /// Returns `true` if `subtune` (0-based) uses CIA1 Timer A speed instead of VBI.
    #[inline]
    pub fn subtune_uses_cia(&self, subtune: usize) -> bool {
        if self.format == SidFormat::Rsid {
            return false;
        }
        let bit = subtune.min(31);
        ((self.speed_flags >> bit) & 1) != 0
    }
}

#[inline]
pub fn is_sid_magic(bytes: &[u8]) -> bool {
    bytes.len() >= 4 && (&bytes[..4] == b"PSID" || &bytes[..4] == b"RSID")
}

fn read_be_u16(bytes: &[u8], off: usize) -> u16 {
    u16::from_be_bytes([bytes[off], bytes[off + 1]])
}

fn read_be_u32(bytes: &[u8], off: usize) -> u32 {
    u32::from_be_bytes([bytes[off], bytes[off + 1], bytes[off + 2], bytes[off + 3]])
}

fn decode_win1252_field(field: &[u8]) -> String {
    let end = field.iter().position(|&b| b == 0).unwrap_or(field.len());
    let mut out = String::with_capacity(end);
    for &b in &field[..end] {
        let ch = match b {
            0x80 => '\u{20AC}',
            0x82 => '\u{201A}',
            0x83 => '\u{0192}',
            0x84 => '\u{201E}',
            0x85 => '\u{2026}',
            0x86 => '\u{2020}',
            0x87 => '\u{2021}',
            0x88 => '\u{02C6}',
            0x89 => '\u{2030}',
            0x8A => '\u{0160}',
            0x8B => '\u{2039}',
            0x8C => '\u{0152}',
            0x8E => '\u{017D}',
            0x91 => '\u{2018}',
            0x92 => '\u{2019}',
            0x93 => '\u{201C}',
            0x94 => '\u{201D}',
            0x95 => '\u{2022}',
            0x96 => '\u{2013}',
            0x97 => '\u{2014}',
            0x98 => '\u{02DC}',
            0x99 => '\u{2122}',
            0x9A => '\u{0161}',
            0x9B => '\u{203A}',
            0x9C => '\u{0153}',
            0x9E => '\u{017E}',
            0x9F => '\u{0178}',
            _ => b as char,
        };
        out.push(ch);
    }
    out.trim().to_string()
}

fn decode_extra_sid_addr(val: u8) -> Option<u16> {
    if val != 0 && (val & 1) == 0 && ((0x42..=0x7E).contains(&val) || (0xE0..=0xFE).contains(&val)) {
        Some(0xD000 | ((val as u16) << 4))
    } else {
        None
    }
}

/// Parses a PSID v1–v4 or RSID v2–v4 binary file.
pub fn parse_sid(bytes: &[u8]) -> Result<ParsedSidHeader, SidParseError> {
    if bytes.len() < 0x76 {
        return Err(SidParseError::TooSmall);
    }

    let format = match &bytes[..4] {
        b"PSID" => SidFormat::Psid,
        b"RSID" => SidFormat::Rsid,
        _ => return Err(SidParseError::InvalidMagic),
    };

    let version = read_be_u16(bytes, 0x04);
    if !(1..=4).contains(&version) || (format == SidFormat::Rsid && version < 2) {
        return Err(SidParseError::UnsupportedVersion(version));
    }

    let min_offset = if version == 1 { 0x76 } else { 0x7C };
    let data_offset = read_be_u16(bytes, 0x06);
    if bytes.len() < min_offset || (data_offset as usize) < min_offset || (data_offset as usize) >= bytes.len() {
        return Err(SidParseError::InvalidDataOffset(data_offset));
    }

    let hdr_load = read_be_u16(bytes, 0x08);
    let mut init_addr = read_be_u16(bytes, 0x0A);
    let play_addr = read_be_u16(bytes, 0x0C);
    let songs = read_be_u16(bytes, 0x0E).clamp(1, 256);
    let start_song = read_be_u16(bytes, 0x10).clamp(1, songs);
    let speed_flags = read_be_u32(bytes, 0x12);

    let title = decode_win1252_field(&bytes[0x16..0x36]);
    let author = decode_win1252_field(&bytes[0x36..0x56]);
    let released = decode_win1252_field(&bytes[0x56..0x76]);

    let (flags, start_page, page_length, second_raw, third_raw) = if version >= 2 {
        (
            read_be_u16(bytes, 0x76),
            bytes[0x78],
            bytes[0x79],
            bytes[0x7A],
            bytes[0x7B],
        )
    } else {
        (0, 0, 0, 0, 0)
    };

    if (flags & 0x01) != 0 {
        return Err(SidParseError::MusNotSupported);
    }
    if format == SidFormat::Rsid && (flags & 0x02) != 0 {
        return Err(SidParseError::BasicRsidNotSupported);
    }

    let clock = SidClock::from_bits(flags >> 2);
    let m0 = SidModel::from_bits(flags >> 4);
    let mut m1 = if version >= 3 { SidModel::from_bits(flags >> 6) } else { SidModel::Unknown };
    let mut m2 = if version >= 4 { SidModel::from_bits(flags >> 8) } else { SidModel::Unknown };
    if m1 == SidModel::Unknown {
        m1 = m0;
    }
    if m2 == SidModel::Unknown {
        m2 = m0;
    }

    let mut sid_addresses = [0xD400u16, 0xD420u16, 0xD440u16];
    let mut num_sids = 1usize;
    if version >= 3 {
        if let Some(a2) = decode_extra_sid_addr(second_raw) {
            sid_addresses[1] = a2;
            num_sids = 2;
        }
    }
    if version >= 4 && num_sids >= 2 {
        if let Some(a3) = decode_extra_sid_addr(third_raw) {
            sid_addresses[2] = a3;
            num_sids = 3;
        }
    }

    let mut payload_offset = data_offset as usize;
    let load_addr = if hdr_load == 0 {
        if payload_offset + 2 > bytes.len() {
            return Err(SidParseError::PayloadOutOfBounds);
        }
        let addr = u16::from_le_bytes([bytes[payload_offset], bytes[payload_offset + 1]]);
        payload_offset += 2;
        addr
    } else {
        hdr_load
    };

    if payload_offset >= bytes.len() {
        return Err(SidParseError::PayloadOutOfBounds);
    }
    let payload = bytes[payload_offset..].to_vec();
    if init_addr == 0 {
        init_addr = load_addr;
    }

    Ok(ParsedSidHeader {
        format,
        version,
        load_addr,
        init_addr,
        play_addr,
        songs,
        start_song,
        speed_flags,
        title,
        author,
        released,
        flags,
        clock,
        sid_models: [m0, m1, m2],
        sid_addresses,
        num_sids,
        start_page,
        page_length,
        md5: md5_hex(bytes),
        payload,
    })
}

/// Computes lowercase 32-char hex RFC 1321 MD5 digest (HVSC `Songlengths.md5` v2 format).
pub fn md5_hex(data: &[u8]) -> String {
    const S: [u32; 64] = [
        7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
        5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
        4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
        6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
    ];
    const K: [u32; 64] = [
        0xD76A_A478, 0xE8C7_B756, 0x2420_70DB, 0xC1BD_CEEE, 0xF57C_0FAF, 0x4787_C62A, 0xA830_4613, 0xFD46_9501,
        0x6980_98D8, 0x8B44_F7AF, 0xFFFF_5BB1, 0x895C_D7BE, 0x6B90_1122, 0xFD98_7193, 0xA679_438E, 0x49B4_0821,
        0xF61E_2562, 0xC040_B340, 0x265E_5A51, 0xE9B6_C7AA, 0xD62F_105D, 0x0244_1453, 0xD8A1_E681, 0xE7D3_FBC8,
        0x21E1_CDE6, 0xC337_07D6, 0xF4D5_0D87, 0x455A_14ED, 0xA9E3_E905, 0xFCEF_A3F8, 0x676F_02D9, 0x8D2A_4C8A,
        0xFFFA_3942, 0x8771_F681, 0x6D9D_6122, 0xFDE5_380C, 0xA4BE_EA44, 0x4BDE_CFA9, 0xF6BB_4B60, 0xBEBF_BC70,
        0x289B_7EC6, 0xEAA1_27FA, 0xD4EF_3085, 0x0488_1D05, 0xD9D4_D039, 0xE6DB_99E5, 0x1FA2_7CF8, 0xC4AC_5665,
        0xF429_2244, 0x432A_FF97, 0xAB94_23A7, 0xFC93_A039, 0x655B_59C3, 0x8F0C_CC92, 0xFFEF_F47D, 0x8584_5DD1,
        0x6FA8_7E4F, 0xFE2C_E6E0, 0xA301_4314, 0x4E08_11A1, 0xF753_7E82, 0xBD3A_F235, 0x2AD7_D2BB, 0xEB86_D391,
    ];

    let mut a0: u32 = 0x6745_2301;
    let mut b0: u32 = 0xEFCD_AB89;
    let mut c0: u32 = 0x98BA_DCFE;
    let mut d0: u32 = 0x1032_5476;

    let bit_len = (data.len() as u64).wrapping_mul(8);
    let mut msg = Vec::with_capacity(((data.len() + 9 + 63) / 64) * 64);
    msg.extend_from_slice(data);
    msg.push(0x80);
    while (msg.len() % 64) != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bit_len.to_le_bytes());

    let mut m = [0u32; 16];
    for chunk in msg.chunks_exact(64) {
        for (i, word) in m.iter_mut().enumerate() {
            let o = i * 4;
            *word = u32::from_le_bytes([chunk[o], chunk[o + 1], chunk[o + 2], chunk[o + 3]]);
        }
        let mut a = a0;
        let mut b = b0;
        let mut c = c0;
        let mut d = d0;
        for i in 0..64 {
            let (f, g) = match i {
                0..=15 => ((b & c) | (!b & d), i),
                16..=31 => ((d & b) | (!d & c), (5 * i + 1) % 16),
                32..=47 => (b ^ c ^ d, (3 * i + 5) % 16),
                _ => (c ^ (b | !d), (7 * i) % 16),
            };
            let f = f.wrapping_add(a).wrapping_add(K[i]).wrapping_add(m[g]);
            a = d;
            d = c;
            c = b;
            b = b.wrapping_add(f.rotate_left(S[i]));
        }
        a0 = a0.wrapping_add(a);
        b0 = b0.wrapping_add(b);
        c0 = c0.wrapping_add(c);
        d0 = d0.wrapping_add(d);
    }

    let mut out = String::with_capacity(32);
    for w in [a0, b0, c0, d0] {
        for byte in w.to_le_bytes() {
            const HEX: &[u8; 16] = b"0123456789abcdef";
            out.push(HEX[(byte >> 4) as usize] as char);
            out.push(HEX[(byte & 0x0F) as usize] as char);
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_psid(version: u16, flags: u16, load: u16, init: u16, play: u16, second: u8, third: u8, payload: &[u8]) -> Vec<u8> {
        let data_off: u16 = if version == 1 { 0x76 } else { 0x7C };
        let mut buf = vec![0u8; data_off as usize];
        buf[..4].copy_from_slice(b"PSID");
        buf[4..6].copy_from_slice(&version.to_be_bytes());
        buf[6..8].copy_from_slice(&data_off.to_be_bytes());
        buf[8..10].copy_from_slice(&load.to_be_bytes());
        buf[10..12].copy_from_slice(&init.to_be_bytes());
        buf[12..14].copy_from_slice(&play.to_be_bytes());
        buf[14..16].copy_from_slice(&3u16.to_be_bytes());
        buf[16..18].copy_from_slice(&2u16.to_be_bytes());
        buf[18..22].copy_from_slice(&0b0010u32.to_be_bytes());
        buf[0x16..0x1F].copy_from_slice(b"Test T\xfcne");
        buf[0x36..0x3C].copy_from_slice(b"Author");
        buf[0x56..0x5A].copy_from_slice(b"2026");
        if version >= 2 {
            buf[0x76..0x78].copy_from_slice(&flags.to_be_bytes());
            buf[0x7A] = second;
            buf[0x7B] = third;
        }
        buf.extend_from_slice(payload);
        buf
    }

    #[test]
    fn md5_matches_rfc1321_vectors() {
        assert_eq!(md5_hex(b""), "d41d8cd98f00b204e9800998ecf8427e");
        assert_eq!(md5_hex(b"abc"), "900150983cd24fb0d6963f7d28e17f72");
        assert_eq!(md5_hex(b"message digest"), "f96b697d7cb7938d525a2f31aaf161d0");
    }

    #[test]
    fn parses_psid_v1_through_v4_and_multi_sid() {
        let p1 = make_psid(1, 0, 0x1000, 0x0000, 0x1003, 0, 0, &[0x60]);
        let h1 = parse_sid(&p1).expect("v1");
        assert_eq!(h1.format, SidFormat::Psid);
        assert_eq!(h1.version, 1);
        assert_eq!(h1.init_addr, 0x1000);
        assert_eq!(h1.songs, 3);
        assert_eq!(h1.start_song, 2);
        assert_eq!(h1.title, "Test Tüne");
        assert!(!h1.subtune_uses_cia(0));
        assert!(h1.subtune_uses_cia(1));
        assert_eq!(h1.num_sids, 1);

        // load_addr == 0 -> LE prefix in payload; 3-SID v4 flags: NTSC (2<<2), 8580 (2<<4), 6581 (1<<6), 8580 (2<<8)
        let flags = (2 << 2) | (2 << 4) | (1 << 6) | (2 << 8);
        let p4 = make_psid(4, flags, 0x0000, 0x2000, 0x2003, 0x50, 0xE0, &[0x00, 0x20, 0x60]);
        let h4 = parse_sid(&p4).expect("v4");
        assert_eq!(h4.load_addr, 0x2000);
        assert_eq!(h4.clock, SidClock::Ntsc);
        assert_eq!(h4.sid_models, [SidModel::Mos8580, SidModel::Mos6581, SidModel::Mos8580]);
        assert_eq!(h4.num_sids, 3);
        assert_eq!(h4.sid_addresses, [0xD400, 0xD500, 0xDE00]);
        assert_eq!(h4.payload, vec![0x60]);
    }

    #[test]
    fn rejects_invalid_mus_and_basic_rsid() {
        assert_eq!(parse_sid(&[0; 10]), Err(SidParseError::TooSmall));
        let mut bad_magic = make_psid(2, 0, 0x1000, 0x1000, 0x1003, 0, 0, &[0x60]);
        bad_magic[0..4].copy_from_slice(b"NOPE");
        assert_eq!(parse_sid(&bad_magic), Err(SidParseError::InvalidMagic));

        let mus = make_psid(2, 0x0001, 0x1000, 0x1000, 0x1003, 0, 0, &[0x60]);
        assert_eq!(parse_sid(&mus), Err(SidParseError::MusNotSupported));

        let mut basic_rsid = make_psid(2, 0x0002, 0x0801, 0, 0, 0, 0, &[0x60]);
        basic_rsid[0..4].copy_from_slice(b"RSID");
        assert_eq!(parse_sid(&basic_rsid), Err(SidParseError::BasicRsidNotSupported));

        let mut rsid_v1 = make_psid(1, 0, 0x1000, 0x1000, 0x1003, 0, 0, &[0x60]);
        rsid_v1[0..4].copy_from_slice(b"RSID");
        assert_eq!(parse_sid(&rsid_v1), Err(SidParseError::UnsupportedVersion(1)));
    }
}
