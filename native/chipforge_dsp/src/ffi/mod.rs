pub mod audio;
pub mod autotune;
pub mod drums;
pub mod greenfield;
pub mod sf2;
pub mod synth;

pub use audio::*;
pub use autotune::*;
pub use drums::*;
pub use greenfield::*;
pub use sf2::*;
pub use synth::*;

use crate::autotune::{trim_preroll_silence, NoteSample, SearchOptions};
use crate::loss::{compute_audio_features, AudioFeatures};
use crate::sid_model::{FilterSpec, SequenceLayerSpec, SidGenome};
use std::collections::HashMap;
use std::panic::{catch_unwind, AssertUnwindSafe, UnwindSafe};
use std::slice;
use std::sync::{LazyLock, Mutex};

const REF_FEATS_CACHE_CAP: usize = 2048;
const LRU_NONE: usize = usize::MAX;

#[derive(Clone, Copy, Eq, PartialEq, Hash, Debug)]
struct RefFeatKey {
    sr: u32,
    midi_pitch: i32,
    eff_gate_bits: u64,
    len: usize,
    h1: u64,
    h2: u64,
}

struct LruEntry {
    key: RefFeatKey,
    feat: AudioFeatures,
    prev: usize,
    next: usize,
}

struct RefFeatsLruCache {
    map: HashMap<RefFeatKey, usize>,
    entries: Vec<LruEntry>,
    head: usize,
    tail: usize,
}

impl RefFeatsLruCache {
    fn new(cap: usize) -> Self {
        Self {
            map: HashMap::with_capacity(cap.min(256)),
            entries: Vec::with_capacity(cap.min(256)),
            head: LRU_NONE,
            tail: LRU_NONE,
        }
    }

    fn unlink(&mut self, idx: usize) {
        let prev = self.entries[idx].prev;
        let next = self.entries[idx].next;
        if prev != LRU_NONE {
            self.entries[prev].next = next;
        } else {
            self.head = next;
        }
        if next != LRU_NONE {
            self.entries[next].prev = prev;
        } else {
            self.tail = prev;
        }
        self.entries[idx].prev = LRU_NONE;
        self.entries[idx].next = LRU_NONE;
    }

    fn push_front(&mut self, idx: usize) {
        let old_head = self.head;
        self.entries[idx].prev = LRU_NONE;
        self.entries[idx].next = old_head;
        if old_head != LRU_NONE {
            self.entries[old_head].prev = idx;
        } else {
            self.tail = idx;
        }
        self.head = idx;
    }

    fn move_to_front(&mut self, idx: usize) {
        if self.head == idx {
            return;
        }
        self.unlink(idx);
        self.push_front(idx);
    }

    fn get(&mut self, key: &RefFeatKey) -> Option<AudioFeatures> {
        let &idx = self.map.get(key)?;
        self.move_to_front(idx);
        Some(self.entries[idx].feat.clone())
    }

    fn insert(&mut self, key: RefFeatKey, feat: AudioFeatures) {
        if let Some(&idx) = self.map.get(&key) {
            self.entries[idx].feat = feat;
            self.move_to_front(idx);
            return;
        }
        if self.entries.len() < REF_FEATS_CACHE_CAP {
            let idx = self.entries.len();
            self.entries.push(LruEntry {
                key,
                feat,
                prev: LRU_NONE,
                next: LRU_NONE,
            });
            self.push_front(idx);
            self.map.insert(key, idx);
        } else {
            let evict_idx = self.tail;
            debug_assert!(evict_idx != LRU_NONE);
            let old_key = self.entries[evict_idx].key;
            self.map.remove(&old_key);
            self.entries[evict_idx].key = key;
            self.entries[evict_idx].feat = feat;
            self.move_to_front(evict_idx);
            self.map.insert(key, evict_idx);
        }
    }
}

static REF_FEATS_CACHE: LazyLock<Mutex<RefFeatsLruCache>> =
    LazyLock::new(|| Mutex::new(RefFeatsLruCache::new(REF_FEATS_CACHE_CAP)));

fn hash_ref_feat_key(w: &[f32], sr: u32, midi_pitch: i32, gate_sec: f64) -> RefFeatKey {
    let mut h1 = 0xCBF2_9CE4_8422_2325u64;
    let mut h2 = 0x9E37_79B9_7F4A_7C15u64;
    let eff_gate_bits = if gate_sec == 0.0 {
        0.0f64.to_bits()
    } else {
        gate_sec.to_bits()
    };
    for (idx, &s) in w.iter().enumerate() {
        let bits = s.to_bits() as u64;
        h1 ^= bits;
        h1 = h1.wrapping_mul(0x0100_0000_01B3);
        let x = bits ^ (idx as u64).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        h2 = h2
            .wrapping_add(x)
            .rotate_left(27)
            .wrapping_mul(0x94D0_49BB_1331_11EB);
    }
    RefFeatKey {
        sr,
        midi_pitch,
        eff_gate_bits,
        len: w.len(),
        h1,
        h2,
    }
}

pub(crate) fn compute_audio_features_cached(
    w: &[f32],
    sr: u32,
    midi_pitch: i32,
    eff_gate: f64,
) -> AudioFeatures {
    let key = hash_ref_feat_key(w, sr, midi_pitch, eff_gate);
    if let Ok(mut guard) = REF_FEATS_CACHE.lock() {
        if let Some(hit) = guard.get(&key) {
            return hit;
        }
    }
    let feat = compute_audio_features(w, sr, midi_pitch, Some(eff_gate), 1.0);
    if let Ok(mut guard) = REF_FEATS_CACHE.lock() {
        guard.insert(key, feat.clone());
    }
    feat
}

pub(crate) fn ffi_guard<T>(default: T, f: impl FnOnce() -> T + UnwindSafe) -> T {
    catch_unwind(f).unwrap_or(default)
}

pub(crate) unsafe fn slice_from_raw_checked<'a, T>(ptr: *const T, len: usize) -> Option<&'a [T]> {
    if ptr.is_null() || len == 0 {
        return None;
    }
    let bytes = len.checked_mul(std::mem::size_of::<T>())?;
    if bytes > isize::MAX as usize {
        return None;
    }
    if !(ptr as usize).is_multiple_of(std::mem::align_of::<T>()) {
        return None;
    }
    Some(slice::from_raw_parts(ptr, len))
}

pub(crate) unsafe fn slice_from_raw_mut_checked<'a, T>(
    ptr: *mut T,
    len: usize,
) -> Option<&'a mut [T]> {
    if ptr.is_null() || len == 0 {
        return None;
    }
    let bytes = len.checked_mul(std::mem::size_of::<T>())?;
    if bytes > isize::MAX as usize {
        return None;
    }
    if !(ptr as usize).is_multiple_of(std::mem::align_of::<T>()) {
        return None;
    }
    Some(slice::from_raw_parts_mut(ptr, len))
}

pub(crate) unsafe fn ptr_ref_checked<'a, T>(ptr: *const T) -> Option<&'a T> {
    slice_from_raw_checked(ptr, 1).map(|s| &s[0])
}

pub(crate) unsafe fn ptr_mut_checked<'a, T>(ptr: *mut T) -> Option<&'a mut T> {
    slice_from_raw_mut_checked(ptr, 1).map(|s| &mut s[0])
}

pub(crate) unsafe fn write_f32_out(wav: &[f32], out_buf: *mut f32, out_len: usize) -> usize {
    let Some(dst) = slice_from_raw_mut_checked(out_buf, out_len) else {
        return wav.len();
    };
    let copy_n = wav.len().min(dst.len());
    dst[..copy_n].copy_from_slice(&wav[..copy_n]);
    copy_n
}

pub(crate) unsafe fn build_scope_slices<'a>(
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) -> (&'a mut [f32], &'a mut [f32]) {
    let s_slice = slice_from_raw_mut_checked(out_scope, scope_len).unwrap_or(&mut []);
    let b_slice = slice_from_raw_mut_checked(out_bins, num_bins).unwrap_or(&mut []);
    (s_slice, b_slice)
}

pub(crate) unsafe fn decode_search_options(opts: *const SearchOptions) -> Option<SearchOptions> {
    if opts.is_null() {
        return Some(SearchOptions::default());
    }
    let s = ptr_ref_checked(opts)?;
    if s.struct_size as usize != std::mem::size_of::<SearchOptions>() {
        return None;
    }
    Some(*s)
}

#[inline]
pub(crate) fn trim_ref_slice(
    w_raw: &[f32],
    sample_rate: u32,
    gate_sec: f32,
    enable_onset_align: bool,
) -> (&[f32], f64) {
    if enable_onset_align {
        let w_trim = trim_preroll_silence(w_raw, sample_rate);
        let trimmed_samples = w_raw.len().saturating_sub(w_trim.len());
        let trim_sec = trimmed_samples as f64 / (sample_rate.max(1) as f64);
        let eff_g = ((gate_sec as f64) - trim_sec).max(0.05);
        (w_trim, eff_g)
    } else {
        (w_raw, gate_sec as f64)
    }
}

pub(crate) fn prepare_trimmed_refs_from_slices<'a>(
    raw_wavs: &[&'a [f32]],
    samp_slice: &[NoteSample],
    sample_rate: u32,
    enable_onset_align: bool,
) -> (Vec<(&'a [f32], f64)>, Vec<AudioFeatures>) {
    let n = samp_slice.len();
    let mut trimmed_refs = Vec::with_capacity(n);
    let mut ref_feats = Vec::with_capacity(n);
    for i in 0..n {
        let (w, eff_g) = trim_ref_slice(
            raw_wavs[i],
            sample_rate,
            samp_slice[i].gate_sec,
            enable_onset_align,
        );
        trimmed_refs.push((w, eff_g));
        ref_feats.push(compute_audio_features_cached(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            eff_g,
        ));
    }
    (trimmed_refs, ref_feats)
}

pub(crate) type TrimmedRefsBatch<'a> = (Vec<(&'a [f32], f64)>, Vec<AudioFeatures>);
pub(crate) type LayerTuple<'a> = (&'a SidGenome, Option<&'a FilterSpec>, f32, u8);

pub(crate) unsafe fn prepare_trimmed_refs<'a>(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samp_slice: &[NoteSample],
    sample_rate: u32,
    enable_onset_align: bool,
) -> Option<TrimmedRefsBatch<'a>> {
    let n = samp_slice.len();
    let wav_ptrs = slice_from_raw_checked(ref_wavs, n)?;
    let lens = slice_from_raw_checked(ref_lens, n)?;
    let mut raw_wavs = Vec::with_capacity(n);
    for i in 0..n {
        raw_wavs.push(slice_from_raw_checked(wav_ptrs[i], lens[i])?);
    }
    Some(prepare_trimmed_refs_from_slices(
        &raw_wavs,
        samp_slice,
        sample_rate,
        enable_onset_align,
    ))
}

pub(crate) unsafe fn collect_layer_tuples<'a>(
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detunes_cents: *const f32,
    layer_vols: *const u8,
    num_layers: usize,
) -> Option<Vec<LayerTuple<'a>>> {
    let g_slice = slice_from_raw_checked(genomes, num_layers)?;
    let f_slice = slice_from_raw_checked(filters, num_layers);
    let d_slice = slice_from_raw_checked(detunes_cents, num_layers);
    let v_slice = slice_from_raw_checked(layer_vols, num_layers);
    let mut layers = Vec::with_capacity(num_layers);
    for k in 0..num_layers {
        let f_opt = f_slice.and_then(|fs| (fs[k].filt_enabled != 0).then_some(&fs[k]));
        let det = d_slice.map_or(0.0, |ds| ds[k]);
        let vol = v_slice.map_or(15, |vs| vs[k]);
        layers.push((&g_slice[k], f_opt, det, vol));
    }
    Some(layers)
}

pub(crate) unsafe fn collect_sequence_layer_specs(
    layer_genomes: *const SidGenome,
    layer_filters: *const FilterSpec,
    layer_detune_cents: *const f32,
    layer_vols: *const u8,
    n_layers: usize,
) -> Option<Vec<SequenceLayerSpec>> {
    let g_slice = slice_from_raw_checked(layer_genomes, n_layers)?;
    let f_slice = slice_from_raw_checked(layer_filters, n_layers);
    let d_slice = slice_from_raw_checked(layer_detune_cents, n_layers);
    let v_slice = slice_from_raw_checked(layer_vols, n_layers);
    let mut layer_specs = Vec::with_capacity(n_layers);
    for k in 0..n_layers {
        layer_specs.push(SequenceLayerSpec {
            genome: g_slice[k],
            filter: f_slice.map_or_else(FilterSpec::default, |fs| fs[k]),
            detune_cents: d_slice.map_or(0.0, |ds| ds[k]),
            vol: v_slice.map_or(15, |vs| vs[k]),
        });
    }
    Some(layer_specs)
}

#[no_mangle]
pub extern "C" fn chipforge_dsp_version() -> u32 {
    ffi_guard(0, AssertUnwindSafe(|| 1))
}

#[no_mangle]
pub extern "C" fn chipforge_cuda_available() -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if crate::cuda_backend::global_cuda_engine().is_some() {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_set_worker_slot(slot: i32) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            crate::autotune::set_worker_slot(slot);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_get_worker_subprogress(slot: i32) -> u64 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| crate::autotune::get_worker_subprogress(slot)),
    )
}

/// Reads packed step/temperature telemetry and top candidate losses for worker `slot`.
///
/// # Safety
///
/// - `out_step_temp`, if non-null, must be aligned and valid for writing a single `u64`.
/// - `out_top_losses`, if non-null and `max_losses > 0`, must be aligned and valid for writing
///   at least `(max_losses as usize).min(8)` `f32` elements.
#[no_mangle]
pub unsafe extern "C" fn chipforge_get_worker_detail(
    slot: i32,
    out_step_temp: *mut u64,
    out_top_losses: *mut f32,
    max_losses: i32,
) -> i32 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let mut buf = [0.0f32; 8];
            let dst_opt = if max_losses > 0 {
                slice_from_raw_mut_checked(out_top_losses, (max_losses as usize).min(8))
            } else {
                None
            };
            let cap = dst_opt.as_ref().map_or(0, |d| d.len());
            let (packed, cnt) = crate::autotune::get_worker_detail(slot, &mut buf[..cap]);
            if let Some(step_out) = ptr_mut_checked(out_step_temp) {
                *step_out = packed;
            }
            if let Some(dst) = dst_opt {
                dst[..cnt].copy_from_slice(&buf[..cnt]);
            }
            cnt as i32
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_set_active_workers_hint(workers: usize) {
    crate::cuda_backend::set_active_workers_hint(workers);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ref_feats_cache_distinguishes_interior_samples_and_evicts_lru() {
        let sr = 22050u32;
        let pitch = 60i32;
        let gate = 0.35f64;
        let mut a = vec![0.0f32; 4096];
        let mut b = vec![0.0f32; 4096];
        for i in 0..4096 {
            let s = (i as f32 * 0.05).sin() * 0.5;
            a[i] = s;
            b[i] = s;
        }
        // Modify only an interior sample well outside any 64-sample head/mid/tail window.
        b[300] += 0.35;
        let ka = hash_ref_feat_key(&a, sr, pitch, gate);
        let kb = hash_ref_feat_key(&b, sr, pitch, gate);
        assert_ne!(ka, kb, "full-slice digest must detect interior differences");

        let mut cache = RefFeatsLruCache::new(REF_FEATS_CACHE_CAP);
        let fa = compute_audio_features(&a, sr, pitch, Some(gate), 1.0);
        let fb = compute_audio_features(&b, sr, pitch, Some(gate), 1.0);
        cache.insert(ka, fa.clone());
        cache.insert(kb, fb.clone());

        // Touch `ka` so `kb` becomes least-recently-used among these two.
        assert!(cache.get(&ka).is_some());

        // Fill remaining capacity to force eviction of the oldest entries (`kb` before `ka` once reached).
        for idx in 2..=REF_FEATS_CACHE_CAP {
            let mut k = ka;
            k.h1 = idx as u64;
            k.h2 = (idx as u64).wrapping_mul(3);
            cache.insert(k, fa.clone());
        }
        assert_eq!(cache.entries.len(), REF_FEATS_CACHE_CAP);
        assert!(cache.get(&kb).is_none(), "LRU entry should be evicted at capacity");

        // Re-touch `ka` before one more insert, verifying `ka` survives when recently used.
        assert!(cache.get(&ka).is_some(), "recently used entry should remain cached");
        let mut k_extra = ka;
        k_extra.h1 = 999_999;
        cache.insert(k_extra, fa);
        assert_eq!(cache.entries.len(), REF_FEATS_CACHE_CAP);
        assert!(cache.get(&ka).is_some(), "LRU eviction must not clear-all");
    }
}
