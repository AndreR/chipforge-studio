use crate::loss::AudioFeatures;
use crate::sid_model::{sanitize_pulsetable, FilterSpec, SidGenome};
use std::fs::File;
use std::io::{BufReader, Read};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU8, Ordering};
use std::sync::{Arc, Mutex, RwLock};

const CFNN_MAGIC: u32 = 0x4346_4E4E;
const CFNN_VERSION: u32 = 1;
const N_FEAT: usize = 500;
const N_TGT: usize = 22;
const RAW_PER_HEAD: usize = 54;

const WAVE_LUT: [u8; 10] = [0x11, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81, 0x17, 0x43];
const FILT_MODES: [u8; 6] = [0x00, 0x90, 0xA0, 0xC0, 0xB0, 0xD0];

const MAX_CFNN_K: usize = 64;
const MAX_CFNN_DIM: usize = 2048;

struct ModelSlot {
    model: RwLock<Option<Arc<SeedPredictorV3>>>,
    auto_init_done: AtomicBool,
    auto_init_lock: Mutex<()>,
    max_seeds: AtomicU8,
}

impl ModelSlot {
    const fn new() -> Self {
        Self {
            model: RwLock::new(None),
            auto_init_done: AtomicBool::new(false),
            auto_init_lock: Mutex::new(()),
            max_seeds: AtomicU8::new(24),
        }
    }

    fn ensure_auto_init(&self) {
        if self.auto_init_done.load(Ordering::Acquire) {
            return;
        }
        let _guard = self.auto_init_lock.lock().unwrap_or_else(|e| e.into_inner());
        if self.auto_init_done.load(Ordering::Acquire) {
            return;
        }
        if let Some(m) = auto_load_model() {
            let mut w = self.model.write().unwrap_or_else(|e| e.into_inner());
            if w.is_none() {
                *w = Some(Arc::new(m));
            }
        }
        self.auto_init_done.store(true, Ordering::Release);
    }

    fn get_model(&self) -> Option<Arc<SeedPredictorV3>> {
        self.ensure_auto_init();
        self.model.read().unwrap_or_else(|e| e.into_inner()).clone()
    }

    fn load_model(&self, path: &str, max_seeds: u8) -> Result<usize, String> {
        let model = SeedPredictorV3::load(Path::new(path))?;
        let k = model.k;
        self.max_seeds.store(max_seeds.max(1), Ordering::Relaxed);
        {
            let mut w = self.model.write().unwrap_or_else(|e| e.into_inner());
            *w = Some(Arc::new(model));
        }
        self.auto_init_done.store(true, Ordering::Release);
        Ok(k)
    }
}

static GLOBAL_SLOT: ModelSlot = ModelSlot::new();

#[inline]
pub fn f16_to_f32(bits: u16) -> f32 {
    let sign = ((bits & 0x8000) as u32) << 16;
    let exp = (bits >> 10) & 0x1F;
    let mant = bits & 0x03FF;

    if exp == 0 {
        if mant == 0 {
            return f32::from_bits(sign);
        }
        let mut m = mant;
        let mut e: i32 = 1;
        while (m & 0x0400) == 0 {
            m <<= 1;
            e -= 1;
        }
        m &= 0x03FF;
        let f_exp = ((e + 112) as u32) << 23;
        let f_mant = (m as u32) << 13;
        f32::from_bits(sign | f_exp | f_mant)
    } else if exp == 31 {
        if mant == 0 {
            f32::from_bits(sign | 0x7F80_0000)
        } else {
            f32::from_bits(sign | 0x7FC0_0000 | ((mant as u32) << 13))
        }
    } else {
        let f_exp = ((exp as u32) + 112) << 23;
        let f_mant = (mant as u32) << 13;
        f32::from_bits(sign | f_exp | f_mant)
    }
}

fn read_u32_le(r: &mut impl Read) -> Result<u32, String> {
    let mut buf = [0u8; 4];
    r.read_exact(&mut buf)
        .map_err(|e| format!("cfnn read u32 failed: {e}"))?;
    Ok(u32::from_le_bytes(buf))
}

fn read_f32_vec(r: &mut impl Read, len: usize) -> Result<Vec<f32>, String> {
    let byte_len = len
        .checked_mul(4)
        .ok_or_else(|| format!("cfnn f32[{len}] byte size overflow"))?;
    let mut raw = vec![0u8; byte_len];
    r.read_exact(&mut raw)
        .map_err(|e| format!("cfnn read f32[{len}] failed: {e}"))?;
    let mut out = Vec::with_capacity(len);
    for (idx, chunk) in raw.as_chunks::<4>().0.iter().enumerate() {
        let v = f32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]);
        if !v.is_finite() {
            return Err(format!("cfnn non-finite f32 value at index {idx}: {v}"));
        }
        out.push(v);
    }
    Ok(out)
}

fn read_f16_as_f32_vec(r: &mut impl Read, len: usize) -> Result<Vec<f32>, String> {
    let byte_len = len
        .checked_mul(2)
        .ok_or_else(|| format!("cfnn f16[{len}] byte size overflow"))?;
    let mut raw = vec![0u8; byte_len];
    r.read_exact(&mut raw)
        .map_err(|e| format!("cfnn read f16[{len}] failed: {e}"))?;
    let mut out = Vec::with_capacity(len);
    for (idx, chunk) in raw.as_chunks::<2>().0.iter().enumerate() {
        let v = f16_to_f32(u16::from_le_bytes([chunk[0], chunk[1]]));
        if !v.is_finite() {
            return Err(format!("cfnn non-finite f16 value at index {idx}: {v}"));
        }
        out.push(v);
    }
    Ok(out)
}

struct ResBlockWeights {
    norm_w: Vec<f32>,
    norm_b: Vec<f32>,
    fc1_w: Vec<f32>,
    fc1_b: Vec<f32>,
    fc2_w: Vec<f32>,
    fc2_b: Vec<f32>,
}

pub struct SeedPredictorV3 {
    pub k: usize,
    pub n_feat: usize,
    pub dim: usize,
    feat_mean: Vec<f32>,
    feat_std: Vec<f32>,
    cnn0_w: Vec<f32>,
    cnn0_b: Vec<f32>,
    cnn2_w: Vec<f32>,
    cnn2_b: Vec<f32>,
    cnn4_w: Vec<f32>,
    cnn4_b: Vec<f32>,
    spec_fc_w: Vec<f32>,
    spec_fc_b: Vec<f32>,
    spec_ln_w: Vec<f32>,
    spec_ln_b: Vec<f32>,
    fuse_fc_w: Vec<f32>,
    fuse_fc_b: Vec<f32>,
    fuse_ln_w: Vec<f32>,
    fuse_ln_b: Vec<f32>,
    blocks: [ResBlockWeights; 3],
    out_norm_w: Vec<f32>,
    out_norm_b: Vec<f32>,
    head_w: Vec<f32>,
    head_b: Vec<f32>,
}

impl SeedPredictorV3 {
    pub fn load(path: &Path) -> Result<Self, String> {
        let file = File::open(path)
            .map_err(|e| format!("open {}: {e}", path.display()))?;
        let mut r = BufReader::new(file);

        let magic = read_u32_le(&mut r)?;
        if magic != CFNN_MAGIC {
            return Err(format!(
                "Invalid CFNN magic 0x{magic:08X} in {} (expected 0x{CFNN_MAGIC:08X})",
                path.display()
            ));
        }
        let version = read_u32_le(&mut r)?;
        if version != CFNN_VERSION {
            return Err(format!("Unsupported CFNN version {version}"));
        }
        let k = read_u32_le(&mut r)? as usize;
        let n_feat = read_u32_le(&mut r)? as usize;
        let dim = read_u32_le(&mut r)? as usize;
        if k == 0 || k > MAX_CFNN_K || n_feat != N_FEAT || dim == 0 || dim > MAX_CFNN_DIM {
            return Err(format!(
                "Invalid CFNN dimensions: k={k} (1..={MAX_CFNN_K}), n_feat={n_feat} (expected {N_FEAT}), dim={dim} (1..={MAX_CFNN_DIM})"
            ));
        }

        let feat_mean = read_f32_vec(&mut r, n_feat)?;
        let feat_std = read_f32_vec(&mut r, n_feat)?;
        for (i, &s) in feat_std.iter().enumerate() {
            if s.is_nan() || s <= 1e-8 {
                return Err(format!(
                    "Invalid CFNN feat_std[{i}]={s} (must be finite and > 1e-8)"
                ));
            }
        }

        let cnn0_w = read_f16_as_f32_vec(&mut r, 32 * 3 * 3)?;
        let cnn0_b = read_f32_vec(&mut r, 32)?;
        let cnn2_w = read_f16_as_f32_vec(&mut r, 64 * 32 * 3 * 3)?;
        let cnn2_b = read_f32_vec(&mut r, 64)?;
        let cnn4_w = read_f16_as_f32_vec(&mut r, 128 * 64 * 3 * 3)?;
        let cnn4_b = read_f32_vec(&mut r, 128)?;

        let spec_in = n_feat
            .checked_sub(384)
            .ok_or_else(|| "Invalid CFNN n_feat < 384".to_string())?;
        let spec_fc_len = 256usize
            .checked_mul(spec_in)
            .ok_or_else(|| "CFNN spec_fc size overflow".to_string())?;
        let spec_fc_w = read_f16_as_f32_vec(&mut r, spec_fc_len)?;
        let spec_fc_b = read_f32_vec(&mut r, 256)?;
        let spec_ln_w = read_f32_vec(&mut r, 256)?;
        let spec_ln_b = read_f32_vec(&mut r, 256)?;

        let fuse_fc_len = dim
            .checked_mul(128 * 6 + 256)
            .ok_or_else(|| "CFNN fuse_fc size overflow".to_string())?;
        let fuse_fc_w = read_f16_as_f32_vec(&mut r, fuse_fc_len)?;
        let fuse_fc_b = read_f32_vec(&mut r, dim)?;
        let fuse_ln_w = read_f32_vec(&mut r, dim)?;
        let fuse_ln_b = read_f32_vec(&mut r, dim)?;

        let dim_sq = dim
            .checked_mul(dim)
            .ok_or_else(|| "CFNN dim*dim overflow".to_string())?;

        let b0 = ResBlockWeights {
            norm_w: read_f32_vec(&mut r, dim)?,
            norm_b: read_f32_vec(&mut r, dim)?,
            fc1_w: read_f16_as_f32_vec(&mut r, dim_sq)?,
            fc1_b: read_f32_vec(&mut r, dim)?,
            fc2_w: read_f16_as_f32_vec(&mut r, dim_sq)?,
            fc2_b: read_f32_vec(&mut r, dim)?,
        };
        let b1 = ResBlockWeights {
            norm_w: read_f32_vec(&mut r, dim)?,
            norm_b: read_f32_vec(&mut r, dim)?,
            fc1_w: read_f16_as_f32_vec(&mut r, dim_sq)?,
            fc1_b: read_f32_vec(&mut r, dim)?,
            fc2_w: read_f16_as_f32_vec(&mut r, dim_sq)?,
            fc2_b: read_f32_vec(&mut r, dim)?,
        };
        let b2 = ResBlockWeights {
            norm_w: read_f32_vec(&mut r, dim)?,
            norm_b: read_f32_vec(&mut r, dim)?,
            fc1_w: read_f16_as_f32_vec(&mut r, dim_sq)?,
            fc1_b: read_f32_vec(&mut r, dim)?,
            fc2_w: read_f16_as_f32_vec(&mut r, dim_sq)?,
            fc2_b: read_f32_vec(&mut r, dim)?,
        };

        let head_b_len = k
            .checked_mul(RAW_PER_HEAD)
            .ok_or_else(|| "CFNN head_b size overflow".to_string())?;
        let head_w_len = head_b_len
            .checked_mul(dim)
            .ok_or_else(|| "CFNN head_w size overflow".to_string())?;

        let out_norm_w = read_f32_vec(&mut r, dim)?;
        let out_norm_b = read_f32_vec(&mut r, dim)?;
        let head_w = read_f16_as_f32_vec(&mut r, head_w_len)?;
        let head_b = read_f32_vec(&mut r, head_b_len)?;

        Ok(Self {
            k,
            n_feat,
            dim,
            feat_mean,
            feat_std,
            cnn0_w,
            cnn0_b,
            cnn2_w,
            cnn2_b,
            cnn4_w,
            cnn4_b,
            spec_fc_w,
            spec_fc_b,
            spec_ln_w,
            spec_ln_b,
            fuse_fc_w,
            fuse_fc_b,
            fuse_ln_w,
            fuse_ln_b,
            blocks: [b0, b1, b2],
            out_norm_w,
            out_norm_b,
            head_w,
            head_b,
        })
    }

    #[inline]
    fn silu(x: f32) -> f32 {
        x / (1.0 + (-x).exp())
    }

    #[inline]
    fn sigmoid(x: f32) -> f32 {
        1.0 / (1.0 + (-x).exp())
    }

    #[inline]
    fn dot(a: &[f32], b: &[f32]) -> f32 {
        let mut s0 = 0.0f32;
        let mut s1 = 0.0f32;
        let mut s2 = 0.0f32;
        let mut s3 = 0.0f32;
        let n = a.len().min(b.len());
        let chunks = n / 4;
        for i in 0..chunks {
            let k = i * 4;
            s0 += a[k] * b[k];
            s1 += a[k + 1] * b[k + 1];
            s2 += a[k + 2] * b[k + 2];
            s3 += a[k + 3] * b[k + 3];
        }
        let mut s = (s0 + s1) + (s2 + s3);
        for i in (chunks * 4)..n {
            s += a[i] * b[i];
        }
        s
    }

    fn linear(x: &[f32], w: &[f32], b: &[f32], out: &mut [f32]) {
        let in_dim = x.len();
        for (o, (&bias, w_row)) in out.iter_mut().zip(b.iter().zip(w.chunks_exact(in_dim))) {
            *o = bias + Self::dot(x, w_row);
        }
    }

    fn layer_norm(x: &mut [f32], w: &[f32], b: &[f32]) {
        let n = x.len() as f32;
        let mean = x.iter().sum::<f32>() / n;
        let var = x.iter().map(|&v| {
            let d = v - mean;
            d * d
        }).sum::<f32>() / n;
        let inv_std = 1.0 / (var + 1e-5).sqrt();
        for ((v, &gamma), &beta) in x.iter_mut().zip(w.iter()).zip(b.iter()) {
            *v = (*v - mean) * inv_std * gamma + beta;
        }
    }

    fn conv2d_3x3_silu(
        inp: &[f32],
        c_in: usize,
        hw_in: (usize, usize),
        weight: &[f32],
        bias: &[f32],
        c_out: usize,
        stride: usize,
    ) -> (Vec<f32>, usize, usize) {
        let (h_in, w_in) = hw_in;
        let h_out = (h_in + 2 - 3) / stride + 1;
        let w_out = (w_in + 2 - 3) / stride + 1;
        let hw_in = h_in * w_in;
        let hw_out = h_out * w_out;
        let col_k = c_in * 9;

        // im2col: [hw_out, col_k] so each spatial output position is a contiguous dot product
        let mut cols = vec![0.0f32; hw_out * col_k];
        for oh in 0..h_out {
            let ih_base = (oh * stride) as isize - 1;
            for ow in 0..w_out {
                let iw_base = (ow * stride) as isize - 1;
                let col_row = &mut cols[(oh * w_out + ow) * col_k..][..col_k];
                for ic in 0..c_in {
                    let in_plane = &inp[ic * hw_in..][..hw_in];
                    let dst = &mut col_row[ic * 9..][..9];
                    for kh in 0..3isize {
                        let ih = ih_base + kh;
                        if ih >= 0 && (ih as usize) < h_in {
                            let row_off = (ih as usize) * w_in;
                            for kw in 0..3isize {
                                let iw = iw_base + kw;
                                if iw >= 0 && (iw as usize) < w_in {
                                    dst[(kh * 3 + kw) as usize] = in_plane[row_off + (iw as usize)];
                                }
                            }
                        }
                    }
                }
            }
        }

        let mut out = vec![0.0f32; c_out * hw_out];
        for oc in 0..c_out {
            let w_row = &weight[oc * col_k..][..col_k];
            let b_val = bias[oc];
            let out_plane = &mut out[oc * hw_out..][..hw_out];
            for pos in 0..hw_out {
                let col_row = &cols[pos * col_k..][..col_k];
                out_plane[pos] = Self::silu(b_val + Self::dot(col_row, w_row));
            }
        }

        (out, h_out, w_out)
    }

    fn avg_pool2d_2x2(inp: &[f32], c: usize, h: usize, w: usize) -> Vec<f32> {
        let h_out = h / 2;
        let w_out = w / 2;
        let hw_in = h * w;
        let hw_out = h_out * w_out;
        let mut out = vec![0.0f32; c * hw_out];
        for ch in 0..c {
            let ip = &inp[ch * hw_in..];
            let op = &mut out[ch * hw_out..];
            for oh in 0..h_out {
                let r0 = (oh * 2) * w;
                let r1 = r0 + w;
                for ow in 0..w_out {
                    let c0 = ow * 2;
                    op[oh * w_out + ow] =
                        0.25 * (ip[r0 + c0] + ip[r0 + c0 + 1] + ip[r1 + c0] + ip[r1 + c0 + 1]);
                }
            }
        }
        out
    }

    pub fn forward(&self, feat: &[f32; N_FEAT]) -> Vec<[f32; N_TGT]> {
        let mut z = [0.0f32; N_FEAT];
        for i in 0..N_FEAT {
            let x = if feat[i].is_finite() { feat[i] } else { 0.0 };
            let std = self.feat_std[i].max(1e-6);
            z[i] = ((x - self.feat_mean[i]) / std).clamp(-10.0, 10.0);
        }

        // CNN branch over z[0..384] -> [1, 16, 24]
        let (c0, h0, w0) = Self::conv2d_3x3_silu(&z[0..384], 1, (16, 24), &self.cnn0_w, &self.cnn0_b, 32, 1);
        let (c1, h1, w1) = Self::conv2d_3x3_silu(&c0, 32, (h0, w0), &self.cnn2_w, &self.cnn2_b, 64, 2);
        let (c2, h2, w2) = Self::conv2d_3x3_silu(&c1, 64, (h1, w1), &self.cnn4_w, &self.cnn4_b, 128, 2);
        let c_feat = Self::avg_pool2d_2x2(&c2, 128, h2, w2); // 128 * 2 * 3 = 768

        // Spec MLP branch over z[384..500]
        let mut s_feat = [0.0f32; 256];
        Self::linear(&z[384..N_FEAT], &self.spec_fc_w, &self.spec_fc_b, &mut s_feat);
        Self::layer_norm(&mut s_feat, &self.spec_ln_w, &self.spec_ln_b);
        for v in &mut s_feat {
            *v = Self::silu(*v);
        }

        // Fuse
        let mut cat = Vec::with_capacity(c_feat.len() + s_feat.len());
        cat.extend_from_slice(&c_feat);
        cat.extend_from_slice(&s_feat);

        let mut h = vec![0.0f32; self.dim];
        Self::linear(&cat, &self.fuse_fc_w, &self.fuse_fc_b, &mut h);
        Self::layer_norm(&mut h, &self.fuse_ln_w, &self.fuse_ln_b);
        for v in &mut h {
            *v = Self::silu(*v);
        }

        // 3x ResBlock
        let mut tmp_norm = vec![0.0f32; self.dim];
        let mut tmp_mid = vec![0.0f32; self.dim];
        let mut tmp_out = vec![0.0f32; self.dim];
        for blk in &self.blocks {
            tmp_norm.copy_from_slice(&h);
            Self::layer_norm(&mut tmp_norm, &blk.norm_w, &blk.norm_b);
            Self::linear(&tmp_norm, &blk.fc1_w, &blk.fc1_b, &mut tmp_mid);
            for v in &mut tmp_mid {
                *v = Self::silu(*v);
            }
            Self::linear(&tmp_mid, &blk.fc2_w, &blk.fc2_b, &mut tmp_out);
            for (hv, &dv) in h.iter_mut().zip(tmp_out.iter()) {
                *hv += dv;
            }
        }

        Self::layer_norm(&mut h, &self.out_norm_w, &self.out_norm_b);
        let mut raw = vec![0.0f32; self.k * RAW_PER_HEAD];
        Self::linear(&h, &self.head_w, &self.head_b, &mut raw);

        let mut preds = Vec::with_capacity(self.k);
        for head_idx in 0..self.k {
            let r = &raw[head_idx * RAW_PER_HEAD..(head_idx + 1) * RAW_PER_HEAD];
            let argmax = |s: &[f32]| -> f32 {
                let mut best_i = 0usize;
                let mut best_v = f32::NEG_INFINITY;
                for (i, &v) in s.iter().enumerate() {
                    if v > best_v {
                        best_v = v;
                        best_i = i;
                    }
                }
                best_i as f32
            };
            let w_cls = argmax(&r[0..10]);
            let aw_cls = argmax(&r[10..20]);
            let mw_cls = argmax(&r[20..30]);
            let fm_cls = argmax(&r[30..36]);
            let cr = &r[36..54];

            preds.push([
                w_cls,
                Self::sigmoid(cr[0]),
                Self::sigmoid(cr[1]),
                Self::sigmoid(cr[2]),
                Self::sigmoid(cr[3]),
                Self::sigmoid(cr[4]),
                cr[5].tanh(),
                Self::sigmoid(cr[6]),
                Self::sigmoid(cr[7]),
                fm_cls,
                Self::sigmoid(cr[8]),
                Self::sigmoid(cr[9]),
                Self::sigmoid(cr[10]),
                cr[11].tanh(),
                aw_cls,
                Self::sigmoid(cr[12]),
                mw_cls,
                Self::sigmoid(cr[13]),
                Self::sigmoid(cr[14]),
                Self::sigmoid(cr[15]),
                cr[16].tanh(),
                Self::sigmoid(cr[17]),
            ]);
        }
        preds
    }
}

#[inline]
fn sanitize_f32(v: f32) -> f32 {
    if v.is_finite() {
        v.clamp(-20.0, 20.0)
    } else {
        0.0
    }
}

pub fn features_to_vec(f: &AudioFeatures, midi_pitch: i32) -> [f32; N_FEAT] {
    let mut out = [0.0f32; N_FEAT];
    out[0..384].copy_from_slice(&f.erb_grid_16x24);
    out[384..432].copy_from_slice(&f.sust_fine_spec);
    out[432..444].copy_from_slice(&f.chroma_vec);
    out[444..468].copy_from_slice(&f.att_erb);
    out[468..483].copy_from_slice(&f.early_decay_curve);
    let scalars = [
        f.onset_rise_ms / 100.0,
        f.sust_early_rms,
        f.sust_late_rms,
        f.rel_rms,
        f.rel_late_rms,
        f.early_flatness,
        f.sust_flatness,
        f.early_crest / 10.0,
        f.sust_crest / 10.0,
        f.early_acf,
        f.sust_acf,
        f.att_centroid / 8000.0,
        f.sust_centroid / 8000.0,
        f.centroid_drop / 4000.0,
        f.sust_vib_cents / 100.0,
        f.tonal_strength,
        (midi_pitch as f32 - 60.0) / 24.0,
    ];
    out[483..500].copy_from_slice(&scalars);
    for v in &mut out {
        *v = sanitize_f32(*v);
    }
    out
}

fn decode_target(tgt: &[f32; N_TGT], dry_only: bool, multispeed: u8) -> (SidGenome, FilterSpec) {
    let mut clean = [0.0f32; N_TGT];
    for (dst, &src) in clean.iter_mut().zip(tgt.iter()) {
        *dst = if src.is_finite() { src } else { 0.0 };
    }
    let tgt = &clean;

    let ms_scale = multispeed.max(1) as u16;
    let wave_cls = (tgt[0].round() as isize).clamp(0, 9) as usize;
    let att = (tgt[1].clamp(0.0, 1.0) * 15.0).round() as u8;
    let dec = (tgt[2].clamp(0.0, 1.0) * 15.0).round() as u8;
    let sus = (tgt[3].clamp(0.0, 1.0) * 15.0).round() as u8;
    let rel = (tgt[4].clamp(0.0, 1.0) * 15.0).round() as u8;
    let ad = (att << 4) | dec;
    let sr = (sus << 4) | rel;
    let pt_init =
        (256.0f32 + tgt[5].clamp(0.0, 1.0) * ((0x0F00 - 0x0100) as f32)).round() as u16;
    let pt_att_delta_i = (tgt[6].clamp(-1.0, 1.0) * 32.0).round() as i32;
    let has_vib = if tgt[7] >= 0.5 { 1u8 } else { 0u8 };
    let ring_mod_ratio = (0.5 + tgt[8].clamp(0.0, 1.0) * 2.5).clamp(0.5, 3.0);
    let filt_cls = (tgt[9].round() as isize).clamp(0, 5) as usize;
    let filt_cutoff = (tgt[10].clamp(0.0, 1.0) * 255.0).round().clamp(4.0, 255.0) as u8;
    let filt_res = (tgt[11].clamp(0.0, 1.0) * 15.0).round() as u8;
    let filt_env_ticks_raw = (tgt[12].clamp(0.0, 1.0) * 40.0).round() as u16;
    let filt_env_ticks = (filt_env_ticks_raw * ms_scale).min(255) as u8;
    let filt_env_step = (tgt[13].clamp(-1.0, 1.0) * 16.0).round().clamp(-16.0, 16.0) as i8;
    let att_wave_cls = (tgt[14].round() as isize).clamp(0, 9) as usize;
    let att_ticks_raw = (tgt[15].clamp(0.0, 1.0) * 4.0).round() as u8;
    let att_ticks = ((att_ticks_raw as u16) * ms_scale).min(15) as u8;
    let mid_wave_cls = (tgt[16].round() as isize).clamp(0, 9) as usize;
    let mid_note_delta = (tgt[17].clamp(0.0, 1.0) * 36.0).round() as i32 - 12;
    let mid_note_off = mid_note_delta.clamp(0, 24) as u8;
    let mid_ticks_raw = (tgt[18].clamp(0.0, 1.0) * 6.0).round() as u8;
    let mid_ticks = ((mid_ticks_raw as u16) * ms_scale).min(15) as u8;
    let wt_loop_flag = tgt[19] >= 0.5;

    let (pt_att_ticks, pt_att_delta) = if pt_att_delta_i != 0 {
        (4, pt_att_delta_i as i8)
    } else {
        (0, 0)
    };
    let (vibdelay, vib_cmp, vib_shift) = if has_vib != 0 {
        (14, 4, 4)
    } else {
        (0, 0, 0)
    };
    let mut g = SidGenome {
        ad,
        sr,
        gatetimer: crate::sid_model::compute_physical_gatetimers(multispeed as i32).0,
        firstwave: 0xFF,
        pt_init,
        pt_att_ticks,
        pt_att_delta,
        has_vib,
        vibdelay,
        vib_cmp,
        vib_shift,
        ring_mod_ratio,
        max_gate_sec: -1.0,
        dur_rows: -1,
        wt_wave: [0u8; 16],
        wt_note: [0u8; 16],
        ..Default::default()
    };

    let has_att = att_ticks > 0 && (att_wave_cls != wave_cls || mid_ticks > 0);
    let has_mid = mid_ticks > 0;
    let mut row = 0usize;
    if has_att {
        g.wt_wave[row] = WAVE_LUT[att_wave_cls];
        g.wt_note[row] = 0x00;
        row += 1;
        g.wt_wave[row] = att_ticks;
        g.wt_note[row] = 0x00;
        row += 1;
    }
    if has_mid {
        g.wt_wave[row] = WAVE_LUT[mid_wave_cls];
        g.wt_note[row] = mid_note_off;
        row += 1;
        g.wt_wave[row] = mid_ticks;
        g.wt_note[row] = 0x00;
        row += 1;
    }
    g.wt_wave[row] = WAVE_LUT[wave_cls];
    g.wt_note[row] = 0x00;
    row += 1;

    g.wt_len = row as u8;
    g.wt_loop = if wt_loop_flag && g.wt_len >= 2 { 0 } else { -1 };
    sanitize_pulsetable(&mut g);

    let f = if dry_only || filt_cls == 0 {
        FilterSpec::default()
    } else {
        FilterSpec {
            filt_enabled: 1,
            filt_mode: FILT_MODES[filt_cls],
            filt_cutoff,
            filt_res,
            filt_voice_mask: 0x07,
            filt_env_ticks: if filt_env_step != 0 {
                filt_env_ticks
            } else {
                0
            },
            filt_env_step,
            filt_env_start: filt_cutoff,
            ..FilterSpec::default()
        }
    };

    (g, f)
}

fn auto_load_model() -> Option<SeedPredictorV3> {
    let mut candidates: Vec<PathBuf> = Vec::new();
    if let Ok(env_path) = std::env::var("CHIPFORGE_NN_SEED_MODEL") {
        let trimmed = env_path.trim();
        if trimmed.eq_ignore_ascii_case("off")
            || trimmed == "0"
            || trimmed.eq_ignore_ascii_case("false")
            || trimmed.eq_ignore_ascii_case("none")
        {
            return None;
        }
        if !trimmed.is_empty() {
            candidates.push(PathBuf::from(trimmed));
        }
    }
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            candidates.push(dir.join("seed_predictor.cfnn"));
        }
    }
    candidates.push(PathBuf::from("tools/ml/seed_predictor.cfnn"));

    for p in candidates {
        if p.exists() {
            if let Ok(m) = SeedPredictorV3::load(&p) {
                return Some(m);
            }
        }
    }
    None
}

fn get_model() -> Option<Arc<SeedPredictorV3>> {
    GLOBAL_SLOT.get_model()
}

pub fn load_neural_seed_model(path: &str, max_seeds: u8) -> Result<usize, String> {
    GLOBAL_SLOT.load_model(path, max_seeds)
}

pub fn decode_neural_seeds(
    feat: &[f32; N_FEAT],
    max_k: usize,
    dry_only: bool,
    multispeed: u8,
) -> Vec<(SidGenome, FilterSpec)> {
    let Some(model) = get_model() else {
        return Vec::new();
    };
    let preds = model.forward(feat);
    let take_n = max_k.min(preds.len());
    preds[..take_n]
        .iter()
        .map(|t| decode_target(t, dry_only, multispeed))
        .collect()
}

/// Predicts candidate `(SidGenome, FilterSpec)` seed pairs for `feat` at `midi_pitch` and `multispeed`.
pub fn predict_seed_pairs_for_features(
    feat: &AudioFeatures,
    midi_pitch: i32,
    multispeed: u8,
) -> Vec<(SidGenome, FilterSpec)> {
    if get_model().is_none() {
        return Vec::new();
    }
    let vec_feat = features_to_vec(feat, midi_pitch);
    let max_k = GLOBAL_SLOT.max_seeds.load(Ordering::Relaxed) as usize;
    decode_neural_seeds(&vec_feat, max_k, false, multispeed)
}

/// Predicts candidate `SidGenome` seeds for `feat` at `midi_pitch` and `multispeed`.
///
/// Note on `FilterSpec`: GT2 filters are section-level rather than per-instrument, so
/// `search_1v` evaluates all candidates against `section_filter`. When `has_section_filter`
/// is `false`, dry predictions (`filt_enabled == 0`) are prioritized ahead of filtered ones.
pub fn predict_seeds_for_features(
    feat: &AudioFeatures,
    midi_pitch: i32,
    has_section_filter: bool,
    multispeed: u8,
) -> Vec<SidGenome> {
    let decoded = predict_seed_pairs_for_features(feat, midi_pitch, multispeed);
    if decoded.is_empty() {
        return Vec::new();
    }
    let mut out = Vec::with_capacity(decoded.len());
    if !has_section_filter {
        for (g, f) in &decoded {
            if f.filt_enabled == 0 && !out.contains(g) {
                out.push(*g);
            }
        }
    }
    for (g, _) in decoded {
        if !out.contains(&g) {
            out.push(g);
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicUsize;
    use std::time::Instant;

    static TMP_SEQ: AtomicUsize = AtomicUsize::new(0);

    struct TempFileGuard(PathBuf);
    impl Drop for TempFileGuard {
        fn drop(&mut self) {
            let _ = std::fs::remove_file(&self.0);
        }
    }

    fn unique_tmp_cfnn_path(tag: &str) -> TempFileGuard {
        let seq = TMP_SEQ.fetch_add(1, Ordering::Relaxed);
        let pid = std::process::id();
        TempFileGuard(std::env::temp_dir().join(format!("cf_test_{tag}_{pid}_{seq}.cfnn")))
    }

    fn require_cfnn_model_or_skip(test_name: &str) -> Option<&'static Path> {
        let cfnn_path = Path::new(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/../../tools/ml/seed_predictor.cfnn"
        ));
        if cfnn_path.exists() {
            return Some(cfnn_path);
        }
        if std::env::var("CHIPFORGE_REQUIRE_ML_MODEL").ok().as_deref() == Some("1") {
            panic!(
                "{test_name}: CHIPFORGE_REQUIRE_ML_MODEL=1 is set, but {} is missing",
                cfnn_path.display()
            );
        }
        eprintln!(
            "SKIPPED ({test_name}): {} not found (set CHIPFORGE_REQUIRE_ML_MODEL=1 to fail instead)",
            cfnn_path.display()
        );
        None
    }

    fn write_synthetic_cfnn(path: &Path, k: usize, dim: usize) {
        use std::io::{BufWriter, Write};
        let mut w = BufWriter::new(File::create(path).expect("create synthetic cfnn"));
        let write_f32s = |out: &mut BufWriter<File>, count: usize, val: f32| {
            let bytes = val.to_le_bytes();
            for _ in 0..count {
                out.write_all(&bytes).unwrap();
            }
        };
        let write_f16s = |out: &mut BufWriter<File>, count: usize, bits: u16| {
            let bytes = bits.to_le_bytes();
            for _ in 0..count {
                out.write_all(&bytes).unwrap();
            }
        };

        w.write_all(&CFNN_MAGIC.to_le_bytes()).unwrap();
        w.write_all(&CFNN_VERSION.to_le_bytes()).unwrap();
        w.write_all(&(k as u32).to_le_bytes()).unwrap();
        w.write_all(&(N_FEAT as u32).to_le_bytes()).unwrap();
        w.write_all(&(dim as u32).to_le_bytes()).unwrap();

        write_f32s(&mut w, N_FEAT, 0.0); // feat_mean
        write_f32s(&mut w, N_FEAT, 1.0); // feat_std

        write_f16s(&mut w, 32 * 3 * 3, 0x3400); // 0.25
        write_f32s(&mut w, 32, 0.0);
        write_f16s(&mut w, 64 * 32 * 3 * 3, 0x2C00); // 0.0625
        write_f32s(&mut w, 64, 0.0);
        write_f16s(&mut w, 128 * 64 * 3 * 3, 0x2C00);
        write_f32s(&mut w, 128, 0.0);

        write_f16s(&mut w, 256 * (N_FEAT - 384), 0x2C00);
        write_f32s(&mut w, 256, 0.0);
        write_f32s(&mut w, 256, 1.0);
        write_f32s(&mut w, 256, 0.0);

        write_f16s(&mut w, dim * (128 * 6 + 256), 0x2C00);
        write_f32s(&mut w, dim, 0.0);
        write_f32s(&mut w, dim, 1.0);
        write_f32s(&mut w, dim, 0.0);

        for _ in 0..3 {
            write_f32s(&mut w, dim, 1.0); // norm_w
            write_f32s(&mut w, dim, 0.0); // norm_b
            write_f16s(&mut w, dim * dim, 0x2C00); // fc1_w
            write_f32s(&mut w, dim, 0.0); // fc1_b
            write_f16s(&mut w, dim * dim, 0x2C00); // fc2_w
            write_f32s(&mut w, dim, 0.0); // fc2_b
        }

        write_f32s(&mut w, dim, 1.0); // out_norm_w
        write_f32s(&mut w, dim, 0.0); // out_norm_b
        write_f16s(&mut w, k * RAW_PER_HEAD * dim, 0x2C00);
        write_f32s(&mut w, k * RAW_PER_HEAD, 0.0);
        w.flush().unwrap();
    }

    #[test]
    fn test_f16_to_f32_special_cases() {
        assert_eq!(f16_to_f32(0x0000), 0.0);
        assert_eq!(f16_to_f32(0x8000).to_bits(), (-0.0f32).to_bits());
        assert_eq!(f16_to_f32(0x3C00), 1.0);
        assert_eq!(f16_to_f32(0xC000), -2.0);
        assert!(f16_to_f32(0x7C00).is_infinite() && f16_to_f32(0x7C00) > 0.0);
        assert!(f16_to_f32(0x7E00).is_nan());
    }

    #[test]
    fn test_cfnn_forward_and_decode() {
        let Some(cfnn_path) = require_cfnn_model_or_skip("test_cfnn_forward_and_decode") else {
            return;
        };
        let model = SeedPredictorV3::load(cfnn_path).expect("load cfnn");
        assert_eq!(model.k, 24);
        assert_eq!(model.n_feat, 500);
        assert_eq!(model.dim, 512);

        let mut feat = [0.0f32; N_FEAT];
        for (i, slot) in feat.iter_mut().enumerate() {
            *slot = -0.5 + (i as f32) / 499.0;
        }

        // Warmup + single forward check (informational latency only; strict < 5 ms check lives in bench_cfnn_forward_latency)
        let _ = model.forward(&feat);
        let t0 = Instant::now();
        let preds = model.forward(&feat);
        let elapsed_ms = t0.elapsed().as_secs_f64() * 1000.0;
        eprintln!("[nn_seed] forward latency: {elapsed_ms:.3} ms");

        assert_eq!(preds.len(), 24);
        for (hi, head) in preds.iter().enumerate() {
            for (vi, &v) in head.iter().enumerate() {
                assert!(v.is_finite(), "head {hi} val {vi} not finite: {v}");
            }
        }

        // Parity check against ONNX Runtime reference on head 0 & head 1
        assert_eq!(preds[0][0], 7.0);
        assert!((preds[0][1] - 0.005027592).abs() < 5e-3, "head0[1]={}", preds[0][1]);
        assert!((preds[0][2] - 0.3156082).abs() < 5e-3, "head0[2]={}", preds[0][2]);
        assert!((preds[0][10] - 0.19146386).abs() < 5e-3, "head0[10]={}", preds[0][10]);
        assert_eq!(preds[1][0], 7.0);
        assert!((preds[1][2] - 0.27788597).abs() < 5e-3, "head1[2]={}", preds[1][2]);

        for head in &preds {
            let (g, f) = decode_target(head, false, 1);
            assert!(g.wt_len >= 1 && g.wt_len <= 5);
            assert!(WAVE_LUT.contains(&g.wt_wave[(g.wt_len as usize) - 1]));
            if f.filt_enabled != 0 {
                assert!(f.filt_cutoff >= 4);
                assert!(f.filt_res <= 15);
            }
        }
    }

    #[test]
    #[ignore = "hardware latency benchmark; run with -- --ignored --test-threads=1"]
    fn bench_cfnn_forward_latency() {
        let Some(cfnn_path) = require_cfnn_model_or_skip("bench_cfnn_forward_latency") else {
            return;
        };
        let model = SeedPredictorV3::load(cfnn_path).expect("load cfnn");
        let mut feat = [0.0f32; N_FEAT];
        for (i, slot) in feat.iter_mut().enumerate() {
            *slot = -0.5 + (i as f32) / 499.0;
        }
        let _ = model.forward(&feat);
        let mut samples_ms = Vec::with_capacity(20);
        for _ in 0..20 {
            let t0 = Instant::now();
            let preds = model.forward(&feat);
            let elapsed_ms = t0.elapsed().as_secs_f64() * 1000.0;
            assert_eq!(preds.len(), 24);
            samples_ms.push(elapsed_ms);
        }
        samples_ms.sort_by(|a, b| a.total_cmp(b));
        let median_ms = samples_ms[samples_ms.len() / 2];
        eprintln!("[nn_seed] forward latency median (20 runs): {median_ms:.3} ms");

        #[cfg(not(debug_assertions))]
        assert!(median_ms < 5.0, "expected median < 5 ms in release, got {median_ms:.3} ms");
    }

    #[test]
    fn test_n1_rwlock_reload_after_none() {
        let cfnn_guard = unique_tmp_cfnn_path("n1_reload");
        write_synthetic_cfnn(&cfnn_guard.0, 4, 16);

        let slot = ModelSlot::new();
        // Simulate auto_load_model() having completed with None (e.g. CHIPFORGE_NN_SEED_MODEL=off)
        slot.auto_init_done.store(true, Ordering::Release);
        assert!(slot.get_model().is_none());

        // Reloading explicitly must update MODEL even after AUTO_INIT_DONE is true
        let k = slot
            .load_model(cfnn_guard.0.to_str().unwrap(), 12)
            .expect("reload synthetic cfnn");
        assert_eq!(k, 4);
        assert!(slot.get_model().is_some());
        assert_eq!(slot.max_seeds.load(Ordering::Relaxed), 12);
    }

    #[test]
    fn test_n2_cfnn_validation_and_nan_safety() {
        use std::io::Write;

        // 1. Out-of-bounds k (> MAX_CFNN_K) must be rejected without OOM
        let bad_dims_guard = unique_tmp_cfnn_path("bad_dims");
        {
            let mut f = File::create(&bad_dims_guard.0).unwrap();
            f.write_all(&CFNN_MAGIC.to_le_bytes()).unwrap();
            f.write_all(&CFNN_VERSION.to_le_bytes()).unwrap();
            f.write_all(&1_000_000u32.to_le_bytes()).unwrap(); // k
            f.write_all(&(N_FEAT as u32).to_le_bytes()).unwrap();
            f.write_all(&512u32.to_le_bytes()).unwrap(); // dim
        }
        let err = SeedPredictorV3::load(&bad_dims_guard.0).err().unwrap();
        assert!(err.contains("Invalid CFNN dimensions"), "unexpected err: {err}");

        // 2. Zero feat_std must be rejected
        let zero_std_guard = unique_tmp_cfnn_path("zero_std");
        {
            let mut f = File::create(&zero_std_guard.0).unwrap();
            f.write_all(&CFNN_MAGIC.to_le_bytes()).unwrap();
            f.write_all(&CFNN_VERSION.to_le_bytes()).unwrap();
            f.write_all(&1u32.to_le_bytes()).unwrap();
            f.write_all(&(N_FEAT as u32).to_le_bytes()).unwrap();
            f.write_all(&64u32.to_le_bytes()).unwrap();
            for _ in 0..N_FEAT {
                f.write_all(&0.0f32.to_le_bytes()).unwrap(); // feat_mean
            }
            for i in 0..N_FEAT {
                let s = if i == 10 { 0.0f32 } else { 1.0f32 };
                f.write_all(&s.to_le_bytes()).unwrap(); // feat_std
            }
        }
        let err = SeedPredictorV3::load(&zero_std_guard.0).err().unwrap();
        assert!(err.contains("feat_std[10]"), "unexpected err: {err}");

        // 3. NaN in tgt must never leak into SidGenome (e.g. ring_mod_ratio)
        let nan_tgt = [f32::NAN; N_TGT];
        let (g, f) = decode_target(&nan_tgt, false, 1);
        assert!(g.ring_mod_ratio.is_finite(), "ring_mod_ratio was NaN");
        assert_eq!(f.filt_enabled, 0);

        // 4. NaN / Inf in forward() input features must produce finite predictions
        let synth_guard = unique_tmp_cfnn_path("nan_fwd");
        write_synthetic_cfnn(&synth_guard.0, 4, 16);
        let model = SeedPredictorV3::load(&synth_guard.0).expect("load synthetic cfnn");
        let mut nan_feat = [0.0f32; N_FEAT];
        nan_feat[0] = f32::NAN;
        nan_feat[499] = f32::INFINITY;
        let preds = model.forward(&nan_feat);
        assert_eq!(preds.len(), 4);
        assert!(preds.iter().flatten().all(|v| v.is_finite()));
    }

    #[test]
    fn test_n3_n4_pitch_and_multispeed() {
        let f = crate::loss::compute_audio_features(&[0.0f32; 4096], 44100, 60, None, 1.0);
        let v48 = features_to_vec(&f, 48);
        let v72 = features_to_vec(&f, 72);
        assert!((v48[499] - (-0.5)).abs() < 1e-6);
        assert!((v72[499] - 0.5).abs() < 1e-6);

        let mut tgt = [0.0f32; N_TGT];
        tgt[0] = 3.0; // pulse
        tgt[14] = 0.0; // triangle attack
        tgt[15] = 0.5; // att_ticks_raw = 2
        tgt[16] = 1.0; // saw mid
        tgt[18] = 0.5; // mid_ticks_raw = 3

        let (g1, _) = decode_target(&tgt, true, 1);
        assert_eq!(g1.gatetimer, crate::sid_model::compute_physical_gatetimers(1).0);
        assert_eq!(g1.wt_wave[1], 2);
        assert_eq!(g1.wt_wave[3], 3);

        let (g2, _) = decode_target(&tgt, true, 2);
        assert_eq!(g2.gatetimer, crate::sid_model::compute_physical_gatetimers(2).0);
        assert_eq!(g2.wt_wave[1], 4);
        assert_eq!(g2.wt_wave[3], 6);

        let (g4, _) = decode_target(&tgt, true, 4);
        assert_eq!(g4.gatetimer, crate::sid_model::compute_physical_gatetimers(4).0);
        assert_eq!(g4.wt_wave[1], 8);
        assert_eq!(g4.wt_wave[3], 12);
    }

    #[test]
    fn public_predict_decode_and_env_off_api_behave_consistently() {
        // Ensure GLOBAL_SLOT auto-init has settled before inspecting CHIPFORGE_NN_SEED_MODEL="off"
        // so we never race with another thread's ensure_auto_init().
        let _initial = get_model();

        struct EnvGuard(Option<String>);
        impl Drop for EnvGuard {
            fn drop(&mut self) {
                match &self.0 {
                    Some(v) => std::env::set_var("CHIPFORGE_NN_SEED_MODEL", v),
                    None => std::env::remove_var("CHIPFORGE_NN_SEED_MODEL"),
                }
            }
        }
        let _env_guard = EnvGuard(std::env::var("CHIPFORGE_NN_SEED_MODEL").ok());
        for off_val in ["off", "0", "false", "none"] {
            std::env::set_var("CHIPFORGE_NN_SEED_MODEL", off_val);
            assert!(auto_load_model().is_none(), "CHIPFORGE_NN_SEED_MODEL={off_val} must disable auto-load");
        }

        // Invalid path on load_neural_seed_model must return Err without clearing or panicking
        let missing_err = load_neural_seed_model("nonexistent_model_path_12345.cfnn", 8);
        assert!(missing_err.is_err());

        // If no model was auto-loaded (e.g. tools/ml/seed_predictor.cfnn absent), load a synthetic one;
        // otherwise use the auto-loaded model directly without disturbing sibling tests.
        let _tmp_guard = if get_model().is_none() {
            let synth = unique_tmp_cfnn_path("pub_api");
            write_synthetic_cfnn(&synth.0, 4, 16);
            let k = load_neural_seed_model(synth.0.to_str().unwrap(), 4).expect("load synthetic");
            assert_eq!(k, 4);
            Some(synth)
        } else {
            None
        };

        let zero_feat = [0.0_f32; N_FEAT];
        let decoded_dry = decode_neural_seeds(&zero_feat, 3, true, 1);
        assert_eq!(decoded_dry.len(), 3);
        assert!(decoded_dry.iter().all(|(_, f)| f.filt_enabled == 0));

        let af = crate::loss::compute_audio_features(&[0.0_f32; 4096], 44_100, 60, None, 1.0);
        let pairs = predict_seed_pairs_for_features(&af, 60, 1);
        assert!(!pairs.is_empty());

        let seeds_no_filt = predict_seeds_for_features(&af, 60, false, 1);
        let seeds_with_filt = predict_seeds_for_features(&af, 60, true, 1);
        assert!(!seeds_no_filt.is_empty());
        assert_eq!(seeds_no_filt.len(), seeds_with_filt.len());
    }
}
