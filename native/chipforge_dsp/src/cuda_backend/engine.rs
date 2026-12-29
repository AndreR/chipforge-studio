use super::microbatch::MicroBatchState;
use super::*;
use std::ffi::c_void;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

/// Builds a warp-homogeneous sorting permutation `(perm, inv_perm)` for `jobs`
/// when `optimal_fused_block_dim(jobs.len()) >= 2` and `jobs` are not already sorted.
pub(super) fn warp_sort_jobs(jobs: &[GpuNoteJob]) -> (Option<Vec<usize>>, Vec<usize>) {
    let n = jobs.len();
    if optimal_fused_block_dim(n) < 2 {
        return (None, Vec::new());
    }
    let mut keys: Vec<(u32, usize)> = Vec::with_capacity(n);
    let mut prev = 0u32;
    let mut sorted = true;
    for (i, j) in jobs.iter().enumerate() {
        let k = warp_sort_key(j);
        if i > 0 && k < prev {
            sorted = false;
        }
        prev = k;
        keys.push((k, i));
    }
    if sorted {
        return (None, Vec::new());
    }
    keys.sort_unstable_by_key(|&(k, _)| k);
    let mut perm = Vec::with_capacity(n);
    let mut inv = vec![0usize; n];
    for (sorted_pos, &(_, orig_i)) in keys.iter().enumerate() {
        perm.push(orig_i);
        inv[orig_i] = sorted_pos;
    }
    (Some(perm), inv)
}

pub struct CudaResidEngine {
    device_name: String,
    sm_major: i32,
    sm_minor: i32,
    multiprocessor_count: i32,
    pub(super) api: CudaDriverApi,
    pub(super) ctx: CUcontext,
    pub(super) module: CUmodule,
    pub(super) fn_fused_batch: CUfunction,
    pub(super) fn_fused_8580_aa: CUfunction,
    pub(super) fn_fused_6581_aa: CUfunction,
    pub(super) fn_fused_8580_1x: Option<CUfunction>,
    pub(super) fn_fused_6581_1x: Option<CUfunction>,
    pub(super) fn_render_dry: CUfunction,
    pub(super) fn_apply_filter_batch: CUfunction,
    pub(super) fn_apply_filter_8580: CUfunction,
    pub(super) fn_apply_filter_6581: Option<CUfunction>,
    pub(super) fn_extract_features: Option<CUfunction>,
    pub(super) fn_mix_layers: Option<CUfunction>,
    pub(super) fn_eval_loss: Option<CUfunction>,
    pub(super) fn_shared_filter: Option<CUfunction>,
    pub(super) fn_extract_stft: Option<CUfunction>,
    pub(super) fn_mix_stft_loss: Option<CUfunction>,
    pub(super) fn_analytic_filter_loss: Option<CUfunction>,
    pub(super) fn_eval_drum_loss: Option<CUfunction>,
    pub(super) d_tables_8580: CUdeviceptr,
    pub(super) d_tables_6581: CUdeviceptr,
    pub(super) alloc: Arc<GpuAllocator>,
    pub(super) masks: Mutex<MaskCache>,
    pub(super) refs: Mutex<RefCaches>,
    pub(super) slots: Vec<Mutex<CudaStreamSlot>>,
    pub(super) active_slots: AtomicUsize,
    pub(super) slot_cursor: AtomicUsize,
    pub(super) mb_state: Mutex<MicroBatchState>,
    pub(super) mb_leader_cv: Condvar,
    pub(super) epoch_start: Instant,
    pub(super) last_concurrent_ms: AtomicU64,
    pub(super) last_idle_sweep_ms: AtomicU64,
    pub(super) mb_launches: AtomicU64,
    pub(super) mb_total_jobs: AtomicU64,
}

unsafe impl Send for CudaResidEngine {}
unsafe impl Sync for CudaResidEngine {}

pub(super) struct AcquiredSlot<'a> {
    guard: Option<std::sync::MutexGuard<'a, CudaStreamSlot>>,
    engine: &'a CudaResidEngine,
    acquired_at: Option<Instant>,
}

impl<'a> std::ops::Deref for AcquiredSlot<'a> {
    type Target = CudaStreamSlot;
    fn deref(&self) -> &Self::Target {
        self.guard.as_ref().expect("AcquiredSlot guard taken")
    }
}

impl<'a> std::ops::DerefMut for AcquiredSlot<'a> {
    fn deref_mut(&mut self) -> &mut Self::Target {
        self.guard.as_mut().expect("AcquiredSlot guard taken")
    }
}

impl<'a> Drop for AcquiredSlot<'a> {
    fn drop(&mut self) {
        if let Some(mut g) = self.guard.take() {
            if !g.stream.is_null() {
                if let Some(sync_fn) = self.engine.api.cu_stream_synchronize {
                    unsafe {
                        let _ = (self.engine.api.cu_ctx_set_current)(self.engine.ctx);
                        let _ = sync_fn(g.stream);
                    }
                }
            }
            g.last_used = Instant::now();
            unsafe {
                g.host_scratch.trim_oversized(&self.engine.api);
            }
            drop(g);
        }
        self.engine.active_slots.fetch_sub(1, Ordering::Relaxed);
        if let Some(t0) = self.acquired_at {
            PROF_SLOT_HELD_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
        }
        self.engine.maybe_sweep_idle();
    }
}

impl Drop for CudaResidEngine {
    fn drop(&mut self) {
        unsafe {
            let _ = (self.api.cu_ctx_set_current)(self.ctx);
            for slot_mu in &self.slots {
                if let Ok(mut slot) = slot_mu.lock() {
                    if !slot.stream.is_null() {
                        if let Some(sync_fn) = self.api.cu_stream_synchronize {
                            let _ = sync_fn(slot.stream);
                        }
                        if let Some(destroy_fn) = self.api.cu_stream_destroy {
                            let _ = destroy_fn(slot.stream);
                        }
                        slot.stream = std::ptr::null_mut();
                    }
                    slot.host_scratch.free_pinned(&self.api);
                    slot.dev_scratch.free_sync_all(&self.api);
                }
            }
            if let Ok(mut mc) = self.masks.lock() {
                mc.clear();
            }
            if let Ok(mut rc) = self.refs.lock() {
                rc.clear();
            }
            self.alloc.trim_pool_to_zero();
            let mut teardown_guard = self.alloc.lifecycle.write().ok();
            if let Some(ref mut alive) = teardown_guard {
                **alive = false;
            }
            if self.d_tables_8580 != 0 {
                let _ = (self.api.cu_mem_free)(self.d_tables_8580);
                self.d_tables_8580 = 0;
            }
            if self.d_tables_6581 != 0 {
                let _ = (self.api.cu_mem_free)(self.d_tables_6581);
                self.d_tables_6581 = 0;
            }
            if !self.module.is_null() {
                if let Some(unload) = self.api.cu_module_unload {
                    let _ = unload(self.module);
                }
                self.module = std::ptr::null_mut();
            }
            if !self.ctx.is_null() {
                let _ = (self.api.cu_ctx_destroy)(self.ctx);
                self.ctx = std::ptr::null_mut();
            }
            if !self.api.hmodule.is_null() {
                FreeLibrary(self.api.hmodule);
                self.api.hmodule = std::ptr::null_mut();
            }
        }
    }
}

impl CudaResidEngine {
    pub fn try_init() -> Option<Self> {
        if let Ok(dis) = std::env::var("CHIPFORGE_DISABLE_CUDA") {
            let d = dis.trim().to_ascii_lowercase();
            if d == "1" || d == "true" || d == "yes" {
                return None;
            }
        }

        let ptx_bytes = load_ptx_image()?;
        let api = unsafe { CudaDriverApi::load()? };

        unsafe {
            if (api.cu_init)(0) != CUDA_SUCCESS {
                FreeLibrary(api.hmodule);
                return None;
            }

            let mut dev_count: i32 = 0;
            if (api.cu_device_get_count)(&mut dev_count) != CUDA_SUCCESS || dev_count <= 0 {
                FreeLibrary(api.hmodule);
                return None;
            }

            let mut best_dev: Option<(CUdevice, i32, i32, i32, String)> = None;
            for ord in 0..dev_count {
                let mut dev: CUdevice = 0;
                if (api.cu_device_get)(&mut dev, ord) != CUDA_SUCCESS {
                    continue;
                }
                let mut major: i32 = 0;
                let mut minor: i32 = 0;
                let mut mps: i32 = 0;
                if (api.cu_device_get_attribute)(
                    &mut major,
                    CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR,
                    dev,
                ) != CUDA_SUCCESS
                {
                    continue;
                }
                if (api.cu_device_get_attribute)(
                    &mut minor,
                    CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR,
                    dev,
                ) != CUDA_SUCCESS
                {
                    minor = 0;
                }
                if major < 7 {
                    continue;
                }
                let _ = (api.cu_device_get_attribute)(
                    &mut mps,
                    CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT,
                    dev,
                );
                let mut name_buf = [0u8; 256];
                let name = if (api.cu_device_get_name)(
                    name_buf.as_mut_ptr(),
                    name_buf.len() as i32,
                    dev,
                ) == CUDA_SUCCESS
                {
                    let end = name_buf
                        .iter()
                        .position(|&b| b == 0)
                        .unwrap_or(name_buf.len());
                    String::from_utf8_lossy(&name_buf[..end]).trim().to_string()
                } else {
                    format!("CUDA Device #{ord}")
                };

                let score = (major * 100 + minor, mps);
                let take = match &best_dev {
                    None => true,
                    Some((_, bmaj, bmin, bmps, _)) => score > (*bmaj * 100 + *bmin, *bmps),
                };
                if take {
                    best_dev = Some((dev, major, minor, mps, name));
                }
            }

            let Some((dev, sm_major, sm_minor, multiprocessor_count, device_name)) = best_dev
            else {
                FreeLibrary(api.hmodule);
                return None;
            };

            let mut ctx: CUcontext = std::ptr::null_mut();
            if (api.cu_ctx_create)(&mut ctx, 0, dev) != CUDA_SUCCESS || ctx.is_null() {
                FreeLibrary(api.hmodule);
                return None;
            }

            let mut module: CUmodule = std::ptr::null_mut();
            if (api.cu_module_load_data)(&mut module, ptx_bytes.as_ptr() as *const c_void)
                != CUDA_SUCCESS
                || module.is_null()
            {
                let _ = (api.cu_ctx_destroy)(ctx);
                FreeLibrary(api.hmodule);
                return None;
            }

            let get_fn = |sym: &[u8]| -> Option<CUfunction> {
                let mut func: CUfunction = std::ptr::null_mut();
                if (api.cu_module_get_function)(&mut func, module, sym.as_ptr()) == CUDA_SUCCESS
                    && !func.is_null()
                {
                    Some(func)
                } else {
                    None
                }
            };

            let fn_fused_batch = get_fn(b"resid_fp_render_fused_batch\0");
            let fn_fused_8580_aa = get_fn(b"resid_fp_render_fused_8580_aa\0");
            let fn_fused_6581_aa = get_fn(b"resid_fp_render_fused_6581_aa\0");
            let fn_fused_8580_1x = get_fn(b"resid_fp_render_fused_8580_1x\0");
            let fn_fused_6581_1x = get_fn(b"resid_fp_render_fused_6581_1x\0");
            let fn_render_dry = get_fn(b"resid_fp_render_dry_batch\0");
            let fn_apply_filter_batch = get_fn(b"resid_fp_apply_filter_batch\0");
            let fn_apply_filter_8580 = get_fn(b"resid_fp_apply_filter_8580\0");
            let fn_apply_filter_6581 = get_fn(b"resid_fp_apply_filter_6581\0");
            let fn_extract_features = get_fn(b"resid_fp_extract_features_batch\0");
            let fn_mix_layers = get_fn(b"resid_fp_mix_layers_batch\0");
            let fn_eval_loss = get_fn(b"resid_fp_eval_loss_batch\0");
            let fn_shared_filter = get_fn(b"resid_fp_shared_filter_batch\0");
            let fn_extract_stft = get_fn(b"resid_fp_extract_stft_batch\0");
            let fn_mix_stft_loss = get_fn(b"resid_fp_mix_stft_loss_batch\0");
            let fn_analytic_filter_loss = get_fn(b"resid_fp_analytic_filter_loss_batch\0");
            let fn_eval_drum_loss = get_fn(b"resid_fp_eval_drum_loss_batch\0");

            if let (Some(fn_feat), Some(set_attr)) = (fn_extract_features, api.cu_func_set_attribute) {
                let _ = set_attr(fn_feat, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 100);
            }
            if let (Some(fn_drum), Some(set_attr)) = (fn_eval_drum_loss, api.cu_func_set_attribute) {
                let _ = set_attr(fn_drum, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 100);
            }
            if let (Some(fn_mix), Some(set_attr)) = (fn_mix_stft_loss, api.cu_func_set_attribute) {
                let _ = set_attr(fn_mix, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 50);
            }
            if let (Some(fn_an), Some(set_attr)) = (fn_analytic_filter_loss, api.cu_func_set_attribute) {
                let _ = set_attr(fn_an, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 50);
            }

            let (
                Some(fn_fused_batch),
                Some(fn_fused_8580_aa),
                Some(fn_fused_6581_aa),
                Some(fn_render_dry),
                Some(fn_apply_filter_batch),
                Some(fn_apply_filter_8580),
            ) = (
                fn_fused_batch,
                fn_fused_8580_aa,
                fn_fused_6581_aa,
                fn_render_dry,
                fn_apply_filter_batch,
                fn_apply_filter_8580,
            )
            else {
                if let Some(unload) = api.cu_module_unload {
                    let _ = unload(module);
                }
                let _ = (api.cu_ctx_destroy)(ctx);
                FreeLibrary(api.hmodule);
                return None;
            };

            let h_t8580 = ChipTablesGpu::from_chip_tables(chip_tables(false));
            let h_t6581 = ChipTablesGpu::from_chip_tables(chip_tables(true));
            let tbl_bytes = std::mem::size_of::<ChipTablesGpu>();

            let mut d_tables_8580: CUdeviceptr = 0;
            let mut d_tables_6581: CUdeviceptr = 0;
            let alloc_ok = (api.cu_mem_alloc)(&mut d_tables_8580, tbl_bytes) == CUDA_SUCCESS
                && (api.cu_mem_alloc)(&mut d_tables_6581, tbl_bytes) == CUDA_SUCCESS
                && (api.cu_memcpy_htod)(
                    d_tables_8580,
                    (&*h_t8580) as *const ChipTablesGpu as *const c_void,
                    tbl_bytes,
                ) == CUDA_SUCCESS
                && (api.cu_memcpy_htod)(
                    d_tables_6581,
                    (&*h_t6581) as *const ChipTablesGpu as *const c_void,
                    tbl_bytes,
                ) == CUDA_SUCCESS;

            if !alloc_ok {
                if d_tables_8580 != 0 {
                    let _ = (api.cu_mem_free)(d_tables_8580);
                }
                if d_tables_6581 != 0 {
                    let _ = (api.cu_mem_free)(d_tables_6581);
                }
                if let Some(unload) = api.cu_module_unload {
                    let _ = unload(module);
                }
                let _ = (api.cu_ctx_destroy)(ctx);
                FreeLibrary(api.hmodule);
                return None;
            }

            let pool: Option<CUmemoryPool> = {
                let mut supported: i32 = 0;
                let has_attr = (api.cu_device_get_attribute)(
                    &mut supported,
                    CU_DEVICE_ATTRIBUTE_MEMORY_POOLS_SUPPORTED,
                    dev,
                ) == CUDA_SUCCESS
                    && supported != 0;
                if has_attr {
                    if let (Some(get_pool), Some(set_attr), Some(_trim), Some(_aa), Some(_fa)) = (
                        api.cu_device_get_default_mem_pool,
                        api.cu_mem_pool_set_attribute,
                        api.cu_mem_pool_trim_to,
                        api.cu_mem_alloc_async,
                        api.cu_mem_free_async,
                    ) {
                        let mut p: CUmemoryPool = std::ptr::null_mut();
                        if get_pool(&mut p, dev) == CUDA_SUCCESS && !p.is_null() {
                            let mut threshold: u64 = u64::MAX;
                            let _ = set_attr(
                                p,
                                CU_MEMPOOL_ATTR_RELEASE_THRESHOLD,
                                (&mut threshold) as *mut u64 as *mut c_void,
                            );
                            Some(p)
                        } else {
                            None
                        }
                    } else {
                        None
                    }
                } else {
                    None
                }
            };
            let alloc = Arc::new(GpuAllocator::new(&api, ctx, pool));

            let mut slots = Vec::with_capacity(NUM_CUDA_STREAMS);
            let now = Instant::now();
            for _ in 0..NUM_CUDA_STREAMS {
                let mut stream: CUstream = std::ptr::null_mut();
                if let Some(create_stream) = api.cu_stream_create {
                    let _ = create_stream(&mut stream, CU_STREAM_NON_BLOCKING);
                }
                slots.push(Mutex::new(CudaStreamSlot {
                    stream,
                    dev_scratch: DeviceScratch::new_stream_scoped(stream, Arc::clone(&alloc)),
                    host_scratch: HostScratch::default(),
                    last_used: now,
                }));
            }

            Some(Self {
                device_name,
                sm_major,
                sm_minor,
                multiprocessor_count,
                api,
                ctx,
                module,
                fn_fused_batch,
                fn_fused_8580_aa,
                fn_fused_6581_aa,
                fn_fused_8580_1x,
                fn_fused_6581_1x,
                fn_render_dry,
                fn_apply_filter_batch,
                fn_apply_filter_8580,
                fn_apply_filter_6581,
                fn_extract_features,
                fn_mix_layers,
                fn_eval_loss,
                fn_shared_filter,
                fn_extract_stft,
                fn_mix_stft_loss,
                fn_analytic_filter_loss,
                fn_eval_drum_loss,
                d_tables_8580,
                d_tables_6581,
                alloc,
                masks: Mutex::new(MaskCache::new()),
                refs: Mutex::new(RefCaches::new()),
                slots,
                active_slots: AtomicUsize::new(0),
                slot_cursor: AtomicUsize::new(0),
                mb_state: Mutex::new(MicroBatchState::default()),
                mb_leader_cv: Condvar::new(),
                epoch_start: now,
                last_concurrent_ms: AtomicU64::new(0),
                last_idle_sweep_ms: AtomicU64::new(0),
                mb_launches: AtomicU64::new(0),
                mb_total_jobs: AtomicU64::new(0),
            })
        }
    }

    pub(super) fn dynamic_scratch_budget_bytes(&self) -> usize {
        const MIN_CHUNK_BUDGET: usize = 64 * 1024 * 1024;
        const MAX_CHUNK_BUDGET: usize = 2 * 1024 * 1024 * 1024;
        let active_w = active_workers_hint()
            .max(self.active_slots.load(Ordering::Relaxed))
            .max(1);
        match self.alloc.query_mem_info() {
            Some((free_b, _total_b)) => (free_b / active_w.saturating_mul(4))
                .clamp(MIN_CHUNK_BUDGET, MAX_CHUNK_BUDGET),
            None => 256 * 1024 * 1024,
        }
    }

    pub fn release_idle_vram(&self) {
        let _ = self.trim_idle_slots(Duration::ZERO, true);
        if let Ok(mut rc) = self.refs.lock() {
            rc.evict_unreferenced_lru(0, 0);
        }
        self.alloc.trim_pool_to_zero();
    }

    pub(super) fn reclaim_for_pressure(&self) {
        let _ = self.trim_idle_slots(Duration::ZERO, false);
        if let Ok(mut rc) = self.refs.lock() {
            rc.evict_unreferenced_lru(0, 0);
        }
        self.alloc.trim_pool_to_zero();
    }

    pub(super) fn maybe_reclaim_for_pressure(&self, extra_bytes: usize) {
        if self.alloc.is_under_pressure(extra_bytes) {
            self.reclaim_for_pressure();
        }
    }

    fn maybe_sweep_idle(&self) {
        let now_ms = self.epoch_start.elapsed().as_millis() as u64;
        let prev_ms = self.last_idle_sweep_ms.load(Ordering::Relaxed);
        if now_ms.saturating_sub(prev_ms) < 2000 {
            return;
        }
        if self
            .last_idle_sweep_ms
            .compare_exchange(prev_ms, now_ms, Ordering::Relaxed, Ordering::Relaxed)
            .is_err()
        {
            return;
        }
        let under_pressure = self.alloc.is_under_pressure(0);
        let freed_any = if under_pressure {
            let f = self.trim_idle_slots(Duration::from_secs(2), false);
            if let Ok(mut rc) = self.refs.lock() {
                rc.evict_unreferenced_lru(8, 8);
            }
            f
        } else {
            self.trim_idle_slots(Duration::from_secs(5), false)
        };
        if freed_any || under_pressure {
            self.alloc.trim_pool_to_zero();
        }
    }

    pub(super) fn trim_idle_slots(&self, max_idle: Duration, trim_host_pinned: bool) -> bool {
        let now = Instant::now();
        let mut freed_bytes = 0usize;
        unsafe {
            let _ = (self.api.cu_ctx_set_current)(self.ctx);
        }
        for slot_mu in &self.slots {
            if let Ok(mut slot) = slot_mu.try_lock() {
                if max_idle.is_zero() || now.saturating_duration_since(slot.last_used) >= max_idle {
                    unsafe {
                        freed_bytes += slot.dev_scratch.free_sync_all(&self.api);
                        if trim_host_pinned {
                            slot.host_scratch.free_pinned(&self.api);
                        }
                    }
                }
            }
        }
        freed_bytes > 0
    }

    fn finish_acquire<'a>(
        &'a self,
        mut guard: std::sync::MutexGuard<'a, CudaStreamSlot>,
        prof_on: bool,
    ) -> AcquiredSlot<'a> {
        guard.last_used = Instant::now();
        let c = self.active_slots.fetch_add(1, Ordering::Relaxed) + 1;
        let acquired_at = if prof_on {
            let c_u64 = c as u64;
            PROF_CONC_SUM.fetch_add(c_u64, Ordering::Relaxed);
            PROF_CONC_SAMPLES.fetch_add(1, Ordering::Relaxed);
            let mut mx = PROF_MAX_CONC_SLOTS.load(Ordering::Relaxed);
            while c_u64 > mx {
                match PROF_MAX_CONC_SLOTS.compare_exchange_weak(
                    mx,
                    c_u64,
                    Ordering::Relaxed,
                    Ordering::Relaxed,
                ) {
                    Ok(_) => break,
                    Err(cur) => mx = cur,
                }
            }
            Some(Instant::now())
        } else {
            None
        };
        AcquiredSlot {
            guard: Some(guard),
            engine: self,
            acquired_at,
        }
    }

    pub(super) fn acquire_slot(&self) -> Result<AcquiredSlot<'_>, String> {
        unsafe {
            self.api
                .check("cuCtxSetCurrent", (self.api.cu_ctx_set_current)(self.ctx))?;
        }
        let prof_on = cuda_prof_enabled();
        let n = self.slots.len();
        for idx in 0..n {
            if let Ok(guard) = self.slots[idx].try_lock() {
                return Ok(self.finish_acquire(guard, prof_on));
            }
        }
        let wait_t0 = prof_on.then(Instant::now);
        let fallback = self.slot_cursor.fetch_add(1, Ordering::Relaxed) % n;
        let guard = self.slots[fallback]
            .lock()
            .map_err(|_| "CUDA stream slot mutex poisoned".to_string())?;
        if let Some(t0) = wait_t0 {
            PROF_SLOT_WAIT_US.fetch_add(t0.elapsed().as_micros() as u64, Ordering::Relaxed);
            PROF_SLOT_WAIT_CALLS.fetch_add(1, Ordering::Relaxed);
        }
        Ok(self.finish_acquire(guard, prof_on))
    }

    #[inline]
    pub(super) unsafe fn htod_async(
        &self,
        dst: CUdeviceptr,
        src: *const c_void,
        bytes: usize,
        stream: CUstream,
        op: &str,
    ) -> Result<(), String> {
        if bytes == 0 {
            return Ok(());
        }
        if !stream.is_null() {
            if let Some(f) = self.api.cu_memcpy_htod_async {
                return self.api.check(op, f(dst, src, bytes, stream));
            }
        }
        self.api.check(op, (self.api.cu_memcpy_htod)(dst, src, bytes))
    }

    #[inline]
    pub(super) unsafe fn dtoh_async(
        &self,
        dst: *mut c_void,
        src: CUdeviceptr,
        bytes: usize,
        stream: CUstream,
        op: &str,
    ) -> Result<(), String> {
        if bytes == 0 {
            return Ok(());
        }
        if !stream.is_null() {
            if let Some(f) = self.api.cu_memcpy_dtoh_async {
                return self.api.check(op, f(dst, src, bytes, stream));
            }
        }
        self.api.check(op, (self.api.cu_memcpy_dtoh)(dst, src, bytes))
    }

    #[inline]
    pub(super) unsafe fn sync_stream(&self, stream: CUstream, op: &str) -> Result<(), String> {
        if !stream.is_null() {
            if let Some(f) = self.api.cu_stream_synchronize {
                return self.api.check(op, f(stream));
            }
        }
        self.api.check(op, (self.api.cu_ctx_synchronize)())
    }

    pub fn device_name(&self) -> &str {
        &self.device_name
    }

    pub fn sm_major(&self) -> i32 {
        self.sm_major
    }

    pub fn sm_minor(&self) -> i32 {
        self.sm_minor
    }

    pub fn multiprocessor_count(&self) -> i32 {
        self.multiprocessor_count
    }

    pub fn has_gpu_feature_extraction(&self) -> bool {
        self.fn_extract_features.is_some()
    }

    pub fn has_cross_sid_mix_gpu(&self) -> bool {
        self.fn_extract_features.is_some() && self.fn_mix_layers.is_some()
    }

    pub fn has_gpu_loss_eval(&self) -> bool {
        self.fn_extract_features.is_some() && self.fn_eval_loss.is_some()
    }

    pub fn has_shared_filter_gpu(&self) -> bool {
        self.fn_shared_filter.is_some() && self.fn_extract_features.is_some()
    }
}
