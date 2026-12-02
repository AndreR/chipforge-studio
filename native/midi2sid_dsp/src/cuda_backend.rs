//! Zero-dependency dynamic CUDA Driver API backend for cycle-exact reSID-fp synthesis.
//!
//! Dynamically loads `nvcuda.dll` at runtime on Windows (`LoadLibraryA` / `GetProcAddress`)
//! with zero external crate dependencies and clean CPU fallback (`try_init() -> None`) on
//! non-Windows targets, systems without an NVIDIA driver, or GPUs older than SM 7.0.

use crate::resid_fp::{chip_tables, ChipTables};
use crate::sid_model::PAL_FPS;
use once_cell::sync::Lazy;

pub const RESID_FLAG_VOICE_FILTERED: u8 = 0x01;
pub const RESID_FLAG_IS_6581: u8 = 0x02;
pub const RESID_FLAG_TRIM_TEST_F0: u8 = 0x04;
pub const RESID_FLAG_PEAK_NORM: u8 = 0x08;

/// Byte-for-byte mirror of `struct ChipTablesGpu` in `cuda/resid_fp_types.h`.
#[repr(C)]
pub struct ChipTablesGpu {
    pub dac: [f32; 12],
    pub env_dac: [f32; 256],
    pub wftable: [f32; 11 * 4096],
    pub wave_zero: f32,
    pub voice_dc: f32,
    pub nonlinearity: f32,
    pub is_6581: i32,
}

const _: () = assert!(std::mem::size_of::<ChipTablesGpu>() == 181_312);

impl ChipTablesGpu {
    pub fn from_chip_tables(src: &ChipTables) -> Box<Self> {
        let mut gpu = Box::new(Self {
            dac: src.dac,
            env_dac: src.env_dac,
            wftable: [0.0f32; 11 * 4096],
            wave_zero: src.wave_zero,
            voice_dc: src.voice_dc,
            nonlinearity: src.nonlinearity,
            is_6581: if src.is_6581 { 1 } else { 0 },
        });
        for row in 0..11 {
            let off = row * 4096;
            gpu.wftable[off..off + 4096].copy_from_slice(&src.wftable[row]);
        }
        gpu
    }
}

/// Per-note input descriptor for `CudaResidEngine::render_fused_batch`.
#[derive(Clone, Debug)]
pub struct GpuNoteJob {
    pub frame_ctrl: Vec<u8>,
    pub frame_freq: Vec<u16>,
    pub frame_pw: Vec<u16>,
    pub frame_ad: Vec<u8>,
    pub frame_sr: Vec<u8>,
    pub frame_cut: Vec<u8>,
    pub frame_res: Vec<u8>,
    pub frame_fmode: Vec<u8>,
    pub voice_is_filtered: bool,
    pub trim_test_f0: bool,
    pub ring_mod_ratio: f32,
}

/// Batch size threshold above which autotuning/batch callers should offload to CUDA.
/// Defaults to `384`, overridable via `MIDI2SID_CUDA_THRESHOLD`.
pub fn cuda_batch_threshold() -> usize {
    static THRESHOLD: Lazy<usize> = Lazy::new(|| {
        std::env::var("MIDI2SID_CUDA_THRESHOLD")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
            .unwrap_or(384)
    });
    *THRESHOLD
}

#[inline]
pub fn default_samples_per_frame(sample_rate: u32) -> usize {
    let sr = sample_rate.max(8000);
    ((sr as f64 / PAL_FPS).round() as usize).max(16)
}

#[cfg(windows)]
#[inline]
fn optimal_fused_block_dim(batch_size: usize) -> u32 {
    if batch_size < 2048 {
        1
    } else {
        32
    }
}

#[cfg(windows)]
#[inline]
fn optimal_filter_block_dim(batch_size: usize) -> u32 {
    if batch_size <= 256 {
        1
    } else if batch_size <= 512 {
        4
    } else if batch_size <= 1024 {
        8
    } else if batch_size < 2048 {
        16
    } else {
        32
    }
}

#[cfg(windows)]
#[inline]
fn pack_slice_padded<T: Copy>(dst: &mut [T], src: &[T], default_val: T) {
    let copy_len = src.len().min(dst.len());
    if copy_len > 0 {
        dst[..copy_len].copy_from_slice(&src[..copy_len]);
    }
    if copy_len < dst.len() {
        let fill = if copy_len > 0 {
            src[copy_len - 1]
        } else {
            default_val
        };
        dst[copy_len..].fill(fill);
    }
}

static GLOBAL_CUDA_ENGINE: Lazy<Option<CudaResidEngine>> = Lazy::new(CudaResidEngine::try_init);

/// Global singleton CUDA reSID-fp engine, initialized lazily on first access.
/// Returns `None` if CUDA is unavailable, disabled (`MIDI2SID_DISABLE_CUDA=1`),
/// `resid_fp_batch.ptx` cannot be found, or no SM >= 7.0 GPU is present.
pub fn global_cuda_engine() -> Option<&'static CudaResidEngine> {
    GLOBAL_CUDA_ENGINE.as_ref()
}

// ============================================================================
// Windows Dynamic nvcuda.dll Driver API Implementation
// ============================================================================

#[cfg(windows)]
mod win_backend {
    use super::*;
    use std::ffi::{c_void, CStr, OsString};
    use std::os::windows::ffi::OsStringExt;
    use std::path::PathBuf;
    use std::sync::Mutex;

    pub type CUresult = i32;
    pub type CUdevice = i32;
    pub type CUcontext = *mut c_void;
    pub type CUmodule = *mut c_void;
    pub type CUfunction = *mut c_void;
    pub type CUstream = *mut c_void;
    pub type CUdeviceptr = u64;

    const CUDA_SUCCESS: CUresult = 0;
    const CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT: i32 = 16;
    const CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR: i32 = 75;
    const CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR: i32 = 76;

    const GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT: u32 = 0x0000_0002;
    const GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS: u32 = 0x0000_0004;

    #[link(name = "kernel32")]
    extern "system" {
        fn LoadLibraryA(lp_lib_file_name: *const u8) -> *mut c_void;
        fn GetProcAddress(h_module: *mut c_void, lp_proc_name: *const u8) -> *mut c_void;
        fn FreeLibrary(h_lib_module: *mut c_void) -> i32;
        fn GetModuleHandleExW(
            dw_flags: u32,
            lp_module_name: *const c_void,
            ph_module: *mut *mut c_void,
        ) -> i32;
        fn GetModuleFileNameW(
            h_module: *mut c_void,
            lp_filename: *mut u16,
            n_size: u32,
        ) -> u32;
    }

    type FnCuInit = unsafe extern "system" fn(flags: u32) -> CUresult;
    type FnCuDeviceGetCount = unsafe extern "system" fn(count: *mut i32) -> CUresult;
    type FnCuDeviceGet = unsafe extern "system" fn(device: *mut CUdevice, ordinal: i32) -> CUresult;
    type FnCuDeviceGetName =
        unsafe extern "system" fn(name: *mut u8, len: i32, dev: CUdevice) -> CUresult;
    type FnCuDeviceGetAttribute =
        unsafe extern "system" fn(pi: *mut i32, attrib: i32, dev: CUdevice) -> CUresult;
    type FnCuCtxCreateV2 =
        unsafe extern "system" fn(pctx: *mut CUcontext, flags: u32, dev: CUdevice) -> CUresult;
    type FnCuCtxSetCurrent = unsafe extern "system" fn(ctx: CUcontext) -> CUresult;
    type FnCuCtxDestroyV2 = unsafe extern "system" fn(ctx: CUcontext) -> CUresult;
    type FnCuModuleLoadData =
        unsafe extern "system" fn(module: *mut CUmodule, image: *const c_void) -> CUresult;
    type FnCuModuleUnload = unsafe extern "system" fn(hmod: CUmodule) -> CUresult;
    type FnCuModuleGetFunction = unsafe extern "system" fn(
        hfunc: *mut CUfunction,
        hmod: CUmodule,
        name: *const u8,
    ) -> CUresult;
    type FnCuMemAllocV2 =
        unsafe extern "system" fn(dptr: *mut CUdeviceptr, bytesize: usize) -> CUresult;
    type FnCuMemFreeV2 = unsafe extern "system" fn(dptr: CUdeviceptr) -> CUresult;
    type FnCuMemcpyHtoDV2 = unsafe extern "system" fn(
        dst_device: CUdeviceptr,
        src_host: *const c_void,
        byte_count: usize,
    ) -> CUresult;
    type FnCuMemcpyDtoHV2 = unsafe extern "system" fn(
        dst_host: *mut c_void,
        src_device: CUdeviceptr,
        byte_count: usize,
    ) -> CUresult;
    type FnCuLaunchKernel = unsafe extern "system" fn(
        f: CUfunction,
        grid_dim_x: u32,
        grid_dim_y: u32,
        grid_dim_z: u32,
        block_dim_x: u32,
        block_dim_y: u32,
        block_dim_z: u32,
        shared_mem_bytes: u32,
        h_stream: CUstream,
        kernel_params: *mut *mut c_void,
        extra: *mut *mut c_void,
    ) -> CUresult;
    type FnCuCtxSynchronize = unsafe extern "system" fn() -> CUresult;
    type FnCuGetErrorName =
        unsafe extern "system" fn(error: CUresult, p_str: *mut *const i8) -> CUresult;

    struct CudaDriverApi {
        hmodule: *mut c_void,
        cu_init: FnCuInit,
        cu_device_get_count: FnCuDeviceGetCount,
        cu_device_get: FnCuDeviceGet,
        cu_device_get_name: FnCuDeviceGetName,
        cu_device_get_attribute: FnCuDeviceGetAttribute,
        cu_ctx_create: FnCuCtxCreateV2,
        cu_ctx_set_current: FnCuCtxSetCurrent,
        cu_ctx_destroy: FnCuCtxDestroyV2,
        cu_module_load_data: FnCuModuleLoadData,
        cu_module_unload: Option<FnCuModuleUnload>,
        cu_module_get_function: FnCuModuleGetFunction,
        cu_mem_alloc: FnCuMemAllocV2,
        cu_mem_free: FnCuMemFreeV2,
        cu_memcpy_htod: FnCuMemcpyHtoDV2,
        cu_memcpy_dtoh: FnCuMemcpyDtoHV2,
        cu_launch_kernel: FnCuLaunchKernel,
        cu_ctx_synchronize: FnCuCtxSynchronize,
        cu_get_error_name: Option<FnCuGetErrorName>,
    }

    impl CudaDriverApi {
        unsafe fn load() -> Option<Self> {
            let hmodule = LoadLibraryA(b"nvcuda.dll\0".as_ptr());
            if hmodule.is_null() {
                return None;
            }

            macro_rules! load_req {
                ($sym:literal, $ty:ty) => {{
                    let p = GetProcAddress(hmodule, concat!($sym, "\0").as_ptr());
                    if p.is_null() {
                        FreeLibrary(hmodule);
                        return None;
                    }
                    std::mem::transmute::<*mut c_void, $ty>(p)
                }};
            }

            macro_rules! load_opt {
                ($sym:literal, $ty:ty) => {{
                    let p = GetProcAddress(hmodule, concat!($sym, "\0").as_ptr());
                    if p.is_null() {
                        None
                    } else {
                        Some(std::mem::transmute::<*mut c_void, $ty>(p))
                    }
                }};
            }

            Some(Self {
                hmodule,
                cu_init: load_req!("cuInit", FnCuInit),
                cu_device_get_count: load_req!("cuDeviceGetCount", FnCuDeviceGetCount),
                cu_device_get: load_req!("cuDeviceGet", FnCuDeviceGet),
                cu_device_get_name: load_req!("cuDeviceGetName", FnCuDeviceGetName),
                cu_device_get_attribute: load_req!("cuDeviceGetAttribute", FnCuDeviceGetAttribute),
                cu_ctx_create: load_req!("cuCtxCreate_v2", FnCuCtxCreateV2),
                cu_ctx_set_current: load_req!("cuCtxSetCurrent", FnCuCtxSetCurrent),
                cu_ctx_destroy: load_req!("cuCtxDestroy_v2", FnCuCtxDestroyV2),
                cu_module_load_data: load_req!("cuModuleLoadData", FnCuModuleLoadData),
                cu_module_unload: load_opt!("cuModuleUnload", FnCuModuleUnload),
                cu_module_get_function: load_req!("cuModuleGetFunction", FnCuModuleGetFunction),
                cu_mem_alloc: load_req!("cuMemAlloc_v2", FnCuMemAllocV2),
                cu_mem_free: load_req!("cuMemFree_v2", FnCuMemFreeV2),
                cu_memcpy_htod: load_req!("cuMemcpyHtoD_v2", FnCuMemcpyHtoDV2),
                cu_memcpy_dtoh: load_req!("cuMemcpyDtoH_v2", FnCuMemcpyDtoHV2),
                cu_launch_kernel: load_req!("cuLaunchKernel", FnCuLaunchKernel),
                cu_ctx_synchronize: load_req!("cuCtxSynchronize", FnCuCtxSynchronize),
                cu_get_error_name: load_opt!("cuGetErrorName", FnCuGetErrorName),
            })
        }

        fn format_err(&self, op: &str, code: CUresult) -> String {
            if let Some(get_name) = self.cu_get_error_name {
                let mut ptr: *const i8 = std::ptr::null();
                unsafe {
                    if get_name(code, &mut ptr) == CUDA_SUCCESS && !ptr.is_null() {
                        if let Ok(name) = CStr::from_ptr(ptr).to_str() {
                            return format!("{op} failed: {name} ({code})");
                        }
                    }
                }
            }
            format!("{op} failed with CUDA error {code}")
        }

        #[inline]
        fn check(&self, op: &str, code: CUresult) -> Result<(), String> {
            if code == CUDA_SUCCESS {
                Ok(())
            } else {
                Err(self.format_err(op, code))
            }
        }
    }

    struct GpuBuffer {
        ptr: CUdeviceptr,
        cap_bytes: usize,
    }

    impl GpuBuffer {
        fn empty() -> Self {
            Self {
                ptr: 0,
                cap_bytes: 0,
            }
        }

        fn ensure(&mut self, api: &CudaDriverApi, min_bytes: usize) -> Result<CUdeviceptr, String> {
            let need = min_bytes.max(1);
            if self.ptr != 0 && self.cap_bytes >= need {
                return Ok(self.ptr);
            }
            if self.ptr != 0 {
                unsafe {
                    let _ = (api.cu_mem_free)(self.ptr);
                }
                self.ptr = 0;
                self.cap_bytes = 0;
            }
            let mut new_ptr: CUdeviceptr = 0;
            let res = unsafe { (api.cu_mem_alloc)(&mut new_ptr, need) };
            api.check("cuMemAlloc_v2", res)?;
            self.ptr = new_ptr;
            self.cap_bytes = need;
            Ok(new_ptr)
        }

        unsafe fn free(&mut self, api: &CudaDriverApi) {
            if self.ptr != 0 {
                let _ = (api.cu_mem_free)(self.ptr);
                self.ptr = 0;
                self.cap_bytes = 0;
            }
        }
    }

    #[derive(Default)]
    struct HostScratch {
        ctrl: Vec<u8>,
        freq: Vec<u16>,
        pw: Vec<u16>,
        ad: Vec<u8>,
        sr: Vec<u8>,
        cut: Vec<u8>,
        res: Vec<u8>,
        fmode: Vec<u8>,
        flags: Vec<u8>,
        rm: Vec<f32>,
        n_frames: Vec<i32>,
        dry_pad: Vec<f32>,
        out_flat: Vec<f32>,
        ep: Vec<f32>,
    }

    struct DeviceScratch {
        ctrl: GpuBuffer,
        freq: GpuBuffer,
        pw: GpuBuffer,
        ad: GpuBuffer,
        sr: GpuBuffer,
        cut: GpuBuffer,
        res: GpuBuffer,
        fmode: GpuBuffer,
        flags: GpuBuffer,
        rm: GpuBuffer,
        n_frames: GpuBuffer,
        dry: GpuBuffer,
        out: GpuBuffer,
        ep: GpuBuffer,
    }

    impl DeviceScratch {
        fn new() -> Self {
            Self {
                ctrl: GpuBuffer::empty(),
                freq: GpuBuffer::empty(),
                pw: GpuBuffer::empty(),
                ad: GpuBuffer::empty(),
                sr: GpuBuffer::empty(),
                cut: GpuBuffer::empty(),
                res: GpuBuffer::empty(),
                fmode: GpuBuffer::empty(),
                flags: GpuBuffer::empty(),
                rm: GpuBuffer::empty(),
                n_frames: GpuBuffer::empty(),
                dry: GpuBuffer::empty(),
                out: GpuBuffer::empty(),
                ep: GpuBuffer::empty(),
            }
        }

        unsafe fn free_all(&mut self, api: &CudaDriverApi) {
            self.ctrl.free(api);
            self.freq.free(api);
            self.pw.free(api);
            self.ad.free(api);
            self.sr.free(api);
            self.cut.free(api);
            self.res.free(api);
            self.fmode.free(api);
            self.flags.free(api);
            self.rm.free(api);
            self.n_frames.free(api);
            self.dry.free(api);
            self.out.free(api);
            self.ep.free(api);
        }
    }

    struct CudaEngineInner {
        api: CudaDriverApi,
        ctx: CUcontext,
        module: CUmodule,
        fn_fused_batch: CUfunction,
        fn_fused_8580_aa: CUfunction,
        fn_fused_6581_aa: CUfunction,
        #[allow(dead_code)]
        fn_render_dry: CUfunction,
        fn_apply_filter_batch: CUfunction,
        fn_apply_filter_8580: CUfunction,
        #[allow(dead_code)]
        fn_transpose_f32: Option<CUfunction>,
        d_tables_8580: CUdeviceptr,
        d_tables_6581: CUdeviceptr,
        dev_scratch: DeviceScratch,
        host_scratch: HostScratch,
    }

    // All CUDA operations on `ctx`, `module`, and reusable device buffers are serialized
    // by `Mutex<CudaEngineInner>` and bind `self.ctx` via `cuCtxSetCurrent` on every call.
    unsafe impl Send for CudaEngineInner {}

    impl Drop for CudaEngineInner {
        fn drop(&mut self) {
            unsafe {
                let _ = (self.api.cu_ctx_set_current)(self.ctx);
                self.dev_scratch.free_all(&self.api);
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

    fn current_module_dir() -> Option<PathBuf> {
        let mut hmod: *mut c_void = std::ptr::null_mut();
        let fn_addr = current_module_dir as *const c_void;
        let ok = unsafe {
            GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS
                    | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                fn_addr,
                &mut hmod,
            )
        };
        if ok == 0 || hmod.is_null() {
            return None;
        }
        let mut buf = vec![0u16; 1024];
        let len = unsafe { GetModuleFileNameW(hmod, buf.as_mut_ptr(), buf.len() as u32) };
        if len == 0 || (len as usize) >= buf.len() {
            return None;
        }
        let os = OsString::from_wide(&buf[..len as usize]);
        PathBuf::from(os).parent().map(|p| p.to_path_buf())
    }

    fn try_read_ptx_file(path: &std::path::Path) -> Option<Vec<u8>> {
        let mut bytes = std::fs::read(path).ok()?;
        if bytes.is_empty() {
            return None;
        }
        if !bytes.ends_with(&[0]) {
            bytes.push(0);
        }
        Some(bytes)
    }

    fn load_ptx_image() -> Option<Vec<u8>> {
        if let Ok(env_path) = std::env::var("MIDI2SID_CUDA_PTX") {
            let trimmed = env_path.trim();
            if !trimmed.is_empty() {
                if let Some(bytes) = try_read_ptx_file(std::path::Path::new(trimmed)) {
                    return Some(bytes);
                }
            }
        }

        let mut candidates: Vec<PathBuf> = Vec::new();
        if let Some(mod_dir) = current_module_dir() {
            candidates.push(mod_dir.join("resid_fp_batch.ptx"));
            candidates.push(mod_dir.join("cuda").join("build").join("resid_fp_batch.ptx"));
            let mut cur = Some(mod_dir.as_path());
            for _ in 0..5 {
                if let Some(dir) = cur {
                    candidates.push(dir.join("cuda").join("build").join("resid_fp_batch.ptx"));
                    candidates.push(
                        dir.join("native")
                            .join("midi2sid_dsp")
                            .join("cuda")
                            .join("build")
                            .join("resid_fp_batch.ptx"),
                    );
                    cur = dir.parent();
                }
            }
        }

        if let Ok(exe_path) = std::env::current_exe() {
            if let Some(exe_dir) = exe_path.parent() {
                candidates.push(exe_dir.join("resid_fp_batch.ptx"));
                candidates.push(exe_dir.join("cuda").join("build").join("resid_fp_batch.ptx"));
                let mut cur = Some(exe_dir);
                for _ in 0..5 {
                    if let Some(dir) = cur {
                        candidates.push(dir.join("cuda").join("build").join("resid_fp_batch.ptx"));
                        candidates.push(
                            dir.join("native")
                                .join("midi2sid_dsp")
                                .join("cuda")
                                .join("build")
                                .join("resid_fp_batch.ptx"),
                        );
                        cur = dir.parent();
                    }
                }
            }
        }

        if let Some(manifest_dir) = option_env!("CARGO_MANIFEST_DIR") {
            candidates.push(
                PathBuf::from(manifest_dir)
                    .join("cuda")
                    .join("build")
                    .join("resid_fp_batch.ptx"),
            );
        }

        candidates.push(PathBuf::from("resid_fp_batch.ptx"));
        candidates.push(PathBuf::from("cuda/build/resid_fp_batch.ptx"));
        candidates.push(PathBuf::from("native/midi2sid_dsp/cuda/build/resid_fp_batch.ptx"));

        for path in candidates {
            if let Some(bytes) = try_read_ptx_file(&path) {
                return Some(bytes);
            }
        }

        #[allow(unknown_lints, unexpected_cfgs)]
        #[cfg(feature = "embed_cuda_ptx")]
        {
            let mut embedded = include_bytes!("../cuda/build/resid_fp_batch.ptx").to_vec();
            if !embedded.ends_with(&[0]) {
                embedded.push(0);
            }
            Some(embedded)
        }
        #[allow(unknown_lints, unexpected_cfgs)]
        #[cfg(not(feature = "embed_cuda_ptx"))]
        {
            None
        }
    }

    pub struct CudaResidEngine {
        device_name: String,
        sm_major: i32,
        sm_minor: i32,
        multiprocessor_count: i32,
        inner: Mutex<CudaEngineInner>,
    }

    impl CudaResidEngine {
        pub fn try_init() -> Option<Self> {
            if let Ok(dis) = std::env::var("MIDI2SID_DISABLE_CUDA") {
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
                let fn_render_dry = get_fn(b"resid_fp_render_dry_batch\0");
                let fn_apply_filter_batch = get_fn(b"resid_fp_apply_filter_batch\0");
                let fn_apply_filter_8580 = get_fn(b"resid_fp_apply_filter_8580\0");
                let fn_transpose_f32 = get_fn(b"resid_fp_transpose_f32\0");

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

                // Upload both ChipTablesGpu structs (8580 & 6581) once to persistent VRAM.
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

                Some(Self {
                    device_name,
                    sm_major,
                    sm_minor,
                    multiprocessor_count,
                    inner: Mutex::new(CudaEngineInner {
                        api,
                        ctx,
                        module,
                        fn_fused_batch,
                        fn_fused_8580_aa,
                        fn_fused_6581_aa,
                        fn_render_dry,
                        fn_apply_filter_batch,
                        fn_apply_filter_8580,
                        fn_transpose_f32,
                        d_tables_8580,
                        d_tables_6581,
                        dev_scratch: DeviceScratch::new(),
                        host_scratch: HostScratch::default(),
                    }),
                })
            }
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

        pub fn render_fused_batch(
            &self,
            jobs: &[GpuNoteJob],
            n_frames: usize,
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            let spf = default_samples_per_frame(sample_rate);
            let (wavs, _) = self.render_fused_batch_ex(
                jobs,
                n_frames,
                spf,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                true,
            )?;
            Ok(wavs)
        }

        #[allow(clippy::too_many_arguments)]
        pub fn render_fused_batch_ex(
            &self,
            jobs: &[GpuNoteJob],
            n_frames: usize,
            samples_per_frame: usize,
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            peak_norm: bool,
        ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
            let batch_size = jobs.len();
            if batch_size == 0 {
                return Ok((Vec::new(), Vec::new()));
            }
            if n_out_samples == 0 {
                return Ok((vec![Vec::new(); batch_size], vec![0.0f32; batch_size]));
            }
            let max_frames = n_frames.max(1);
            let spf = samples_per_frame.max(1);
            let sr = sample_rate.max(8000);

            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
            let inner = &mut *guard;

            unsafe {
                inner
                    .api
                    .check("cuCtxSetCurrent", (inner.api.cu_ctx_set_current)(inner.ctx))?;
            }

            let total_frames = batch_size
                .checked_mul(max_frames)
                .ok_or_else(|| "CUDA batch frame count overflow".to_string())?;
            let total_out = batch_size
                .checked_mul(n_out_samples)
                .ok_or_else(|| "CUDA batch output sample count overflow".to_string())?;

            {
                let hs = &mut inner.host_scratch;
                hs.ctrl.resize(total_frames, 0);
                hs.freq.resize(total_frames, 0);
                hs.pw.resize(total_frames, 0x0800);
                hs.ad.resize(total_frames, 0);
                hs.sr.resize(total_frames, 0);
                hs.cut.resize(total_frames, 0xFF);
                hs.res.resize(total_frames, 0);
                hs.fmode.resize(total_frames, 0x90);
                hs.flags.resize(batch_size, 0);
                hs.rm.resize(batch_size, 1.0);
                hs.n_frames.resize(batch_size, max_frames as i32);
                hs.out_flat.resize(total_out, 0.0);
                hs.ep.resize(batch_size, 0.0);

                for (i, job) in jobs.iter().enumerate() {
                    let base = i * max_frames;
                    let end = base + max_frames;
                    pack_slice_padded(&mut hs.ctrl[base..end], &job.frame_ctrl, 0);
                    pack_slice_padded(&mut hs.freq[base..end], &job.frame_freq, 0);
                    pack_slice_padded(&mut hs.pw[base..end], &job.frame_pw, 0x0800);
                    pack_slice_padded(&mut hs.ad[base..end], &job.frame_ad, 0);
                    pack_slice_padded(&mut hs.sr[base..end], &job.frame_sr, 0);
                    pack_slice_padded(&mut hs.cut[base..end], &job.frame_cut, 0xFF);
                    pack_slice_padded(&mut hs.res[base..end], &job.frame_res, 0);
                    pack_slice_padded(&mut hs.fmode[base..end], &job.frame_fmode, 0x90);

                    let mut fl = 0u8;
                    if job.voice_is_filtered {
                        fl |= RESID_FLAG_VOICE_FILTERED;
                    }
                    if is_6581 {
                        fl |= RESID_FLAG_IS_6581;
                    }
                    if job.trim_test_f0 {
                        fl |= RESID_FLAG_TRIM_TEST_F0;
                    }
                    if peak_norm {
                        fl |= RESID_FLAG_PEAK_NORM;
                    }
                    hs.flags[i] = fl;
                    hs.rm[i] = job.ring_mod_ratio;

                    let job_nf = job
                        .frame_ctrl
                        .len()
                        .min(job.frame_freq.len())
                        .min(job.frame_pw.len())
                        .min(job.frame_ad.len())
                        .min(job.frame_sr.len())
                        .clamp(1, max_frames);
                    hs.n_frames[i] = job_nf as i32;
                }
            }

            let d_ctrl = inner.dev_scratch.ctrl.ensure(&inner.api, total_frames)?;
            let d_freq = inner
                .dev_scratch
                .freq
                .ensure(&inner.api, total_frames * std::mem::size_of::<u16>())?;
            let d_pw = inner
                .dev_scratch
                .pw
                .ensure(&inner.api, total_frames * std::mem::size_of::<u16>())?;
            let d_ad = inner.dev_scratch.ad.ensure(&inner.api, total_frames)?;
            let d_sr = inner.dev_scratch.sr.ensure(&inner.api, total_frames)?;
            let d_cut = inner.dev_scratch.cut.ensure(&inner.api, total_frames)?;
            let d_res = inner.dev_scratch.res.ensure(&inner.api, total_frames)?;
            let d_fmode = inner.dev_scratch.fmode.ensure(&inner.api, total_frames)?;
            let d_flags = inner.dev_scratch.flags.ensure(&inner.api, batch_size)?;
            let d_rm = inner
                .dev_scratch
                .rm
                .ensure(&inner.api, batch_size * std::mem::size_of::<f32>())?;
            let d_n_frames = inner
                .dev_scratch
                .n_frames
                .ensure(&inner.api, batch_size * std::mem::size_of::<i32>())?;
            let d_out = inner
                .dev_scratch
                .out
                .ensure(&inner.api, total_out * std::mem::size_of::<f32>())?;
            let d_ep = inner
                .dev_scratch
                .ep
                .ensure(&inner.api, batch_size * std::mem::size_of::<f32>())?;

            unsafe {
                let api = &inner.api;
                let hs = &inner.host_scratch;
                api.check(
                    "cuMemcpyHtoD_v2(ctrl)",
                    (api.cu_memcpy_htod)(d_ctrl, hs.ctrl.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(freq)",
                    (api.cu_memcpy_htod)(
                        d_freq,
                        hs.freq.as_ptr() as *const c_void,
                        total_frames * std::mem::size_of::<u16>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(pw)",
                    (api.cu_memcpy_htod)(
                        d_pw,
                        hs.pw.as_ptr() as *const c_void,
                        total_frames * std::mem::size_of::<u16>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(ad)",
                    (api.cu_memcpy_htod)(d_ad, hs.ad.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(sr)",
                    (api.cu_memcpy_htod)(d_sr, hs.sr.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(cut)",
                    (api.cu_memcpy_htod)(d_cut, hs.cut.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(res)",
                    (api.cu_memcpy_htod)(d_res, hs.res.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(fmode)",
                    (api.cu_memcpy_htod)(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(flags)",
                    (api.cu_memcpy_htod)(d_flags, hs.flags.as_ptr() as *const c_void, batch_size),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(rm)",
                    (api.cu_memcpy_htod)(
                        d_rm,
                        hs.rm.as_ptr() as *const c_void,
                        batch_size * std::mem::size_of::<f32>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(n_frames)",
                    (api.cu_memcpy_htod)(
                        d_n_frames,
                        hs.n_frames.as_ptr() as *const c_void,
                        batch_size * std::mem::size_of::<i32>(),
                    ),
                )?;

                let kernel_fn = if aa_decimation {
                    if is_6581 {
                        inner.fn_fused_6581_aa
                    } else {
                        inner.fn_fused_8580_aa
                    }
                } else {
                    inner.fn_fused_batch
                };

                let mut arg_t8580 = inner.d_tables_8580;
                let mut arg_t6581 = inner.d_tables_6581;
                let mut arg_ctrl = d_ctrl;
                let mut arg_freq = d_freq;
                let mut arg_pw = d_pw;
                let mut arg_ad = d_ad;
                let mut arg_sr = d_sr;
                let mut arg_cut = d_cut;
                let mut arg_res = d_res;
                let mut arg_fmode = d_fmode;
                let mut arg_flags = d_flags;
                let mut arg_rm = d_rm;
                let mut arg_n_frames = d_n_frames;
                let mut arg_out = d_out;
                let mut arg_ep = d_ep;
                let mut arg_batch = batch_size as i32;
                let mut arg_max_frames = max_frames as i32;
                let mut arg_spf = spf as i32;
                let mut arg_n_out = n_out_samples as i32;
                let mut arg_sr_hz = sr;
                let mut arg_aa = if aa_decimation { 1i32 } else { 0i32 };
                let mut arg_out_note_stride = n_out_samples as i32;
                let mut arg_out_sample_stride = 1i32;

                let mut params: [*mut c_void; 23] = [
                    (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_ctrl) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_freq) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_pw) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_ad) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_sr) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_flags) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_rm) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_n_frames) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_ep) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_batch) as *mut i32 as *mut c_void,
                    (&mut arg_max_frames) as *mut i32 as *mut c_void,
                    (&mut arg_spf) as *mut i32 as *mut c_void,
                    (&mut arg_n_out) as *mut i32 as *mut c_void,
                    (&mut arg_sr_hz) as *mut u32 as *mut c_void,
                    (&mut arg_aa) as *mut i32 as *mut c_void,
                    (&mut arg_out_note_stride) as *mut i32 as *mut c_void,
                    (&mut arg_out_sample_stride) as *mut i32 as *mut c_void,
                ];

                let block_dim = optimal_fused_block_dim(batch_size);
                let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;

                api.check(
                    "cuLaunchKernel(resid_fp_render_fused)",
                    (api.cu_launch_kernel)(
                        kernel_fn,
                        grid_dim,
                        1,
                        1,
                        block_dim,
                        1,
                        1,
                        0,
                        std::ptr::null_mut(),
                        params.as_mut_ptr(),
                        std::ptr::null_mut(),
                    ),
                )?;
                api.check("cuCtxSynchronize", (api.cu_ctx_synchronize)())?;
                api.check(
                    "cuMemcpyDtoH_v2(out)",
                    (api.cu_memcpy_dtoh)(
                        inner.host_scratch.out_flat.as_mut_ptr() as *mut c_void,
                        d_out,
                        total_out * std::mem::size_of::<f32>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyDtoH_v2(ep)",
                    (api.cu_memcpy_dtoh)(
                        inner.host_scratch.ep.as_mut_ptr() as *mut c_void,
                        d_ep,
                        batch_size * std::mem::size_of::<f32>(),
                    ),
                )?;
            }

            let out_flat = &inner.host_scratch.out_flat;
            let mut wavs = Vec::with_capacity(batch_size);
            for i in 0..batch_size {
                let start = i * n_out_samples;
                wavs.push(out_flat[start..start + n_out_samples].to_vec());
            }
            let eps = inner.host_scratch.ep[..batch_size].to_vec();
            Ok((wavs, eps))
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_batch(
            &self,
            dry_wav: &[f32],
            n_frames: usize,
            filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            let spf = default_samples_per_frame(sample_rate);
            self.apply_filter_grid_batch_ex(
                dry_wav,
                n_frames,
                spf,
                filter_frames,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                false,
                true,
            )
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_batch_ex(
            &self,
            dry_wav: &[f32],
            n_frames: usize,
            samples_per_frame: usize,
            filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            trim_test_f0: bool,
            peak_norm: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            let batch_size = filter_frames.len();
            if batch_size == 0 {
                return Ok(Vec::new());
            }
            if n_out_samples == 0 || dry_wav.is_empty() {
                return Ok(vec![vec![0.0f32; n_out_samples]; batch_size]);
            }

            let max_frames = n_frames.max(1);
            let spf = samples_per_frame.max(1);
            let sr = sample_rate.max(8000);
            let os = if aa_decimation { 4usize } else { 1usize };
            let expected_dry = n_out_samples
                .checked_mul(os)
                .ok_or_else(|| "CUDA dry sample count overflow".to_string())?;

            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
            let inner = &mut *guard;

            unsafe {
                inner
                    .api
                    .check("cuCtxSetCurrent", (inner.api.cu_ctx_set_current)(inner.ctx))?;
            }

            let total_frames = batch_size
                .checked_mul(max_frames)
                .ok_or_else(|| "CUDA filter grid frame count overflow".to_string())?;
            let total_out = batch_size
                .checked_mul(n_out_samples)
                .ok_or_else(|| "CUDA filter grid output count overflow".to_string())?;

            {
                let hs = &mut inner.host_scratch;
                hs.cut.resize(total_frames, 0xFF);
                hs.res.resize(total_frames, 0);
                hs.fmode.resize(total_frames, 0x90);
                hs.flags.resize(batch_size, 0);
                hs.out_flat.resize(total_out, 0.0);

                for (i, (cut, res, fmode, voice_filtered)) in filter_frames.iter().enumerate() {
                    let base = i * max_frames;
                    let end = base + max_frames;
                    pack_slice_padded(&mut hs.cut[base..end], cut, 0xFF);
                    pack_slice_padded(&mut hs.res[base..end], res, 0);
                    pack_slice_padded(&mut hs.fmode[base..end], fmode, 0x90);

                    let mut fl = 0u8;
                    if *voice_filtered {
                        fl |= RESID_FLAG_VOICE_FILTERED;
                    }
                    if is_6581 {
                        fl |= RESID_FLAG_IS_6581;
                    }
                    if trim_test_f0 {
                        fl |= RESID_FLAG_TRIM_TEST_F0;
                    }
                    if peak_norm {
                        fl |= RESID_FLAG_PEAK_NORM;
                    }
                    hs.flags[i] = fl;
                }
            }

            let d_dry = inner
                .dev_scratch
                .dry
                .ensure(&inner.api, expected_dry * std::mem::size_of::<f32>())?;
            let d_cut = inner.dev_scratch.cut.ensure(&inner.api, total_frames)?;
            let d_res = inner.dev_scratch.res.ensure(&inner.api, total_frames)?;
            let d_fmode = inner.dev_scratch.fmode.ensure(&inner.api, total_frames)?;
            let d_flags = inner.dev_scratch.flags.ensure(&inner.api, batch_size)?;
            let d_out = inner
                .dev_scratch
                .out
                .ensure(&inner.api, total_out * std::mem::size_of::<f32>())?;

            let dry_src_ptr = if dry_wav.len() >= expected_dry {
                dry_wav.as_ptr()
            } else {
                let dp = &mut inner.host_scratch.dry_pad;
                dp.clear();
                dp.resize(expected_dry, 0.0);
                dp[..dry_wav.len()].copy_from_slice(dry_wav);
                dp.as_ptr()
            };

            unsafe {
                let api = &inner.api;
                let hs = &inner.host_scratch;
                api.check(
                    "cuMemcpyHtoD_v2(dry)",
                    (api.cu_memcpy_htod)(
                        d_dry,
                        dry_src_ptr as *const c_void,
                        expected_dry * std::mem::size_of::<f32>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(cut)",
                    (api.cu_memcpy_htod)(d_cut, hs.cut.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(res)",
                    (api.cu_memcpy_htod)(d_res, hs.res.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(fmode)",
                    (api.cu_memcpy_htod)(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(flags)",
                    (api.cu_memcpy_htod)(d_flags, hs.flags.as_ptr() as *const c_void, batch_size),
                )?;

                let kernel_fn = if is_6581 {
                    inner.fn_apply_filter_batch
                } else {
                    inner.fn_apply_filter_8580
                };

                let mut arg_t8580 = inner.d_tables_8580;
                let mut arg_t6581 = inner.d_tables_6581;
                let mut arg_dry = d_dry;
                let mut arg_dry_indices: CUdeviceptr = 0;
                let mut arg_cut = d_cut;
                let mut arg_res = d_res;
                let mut arg_fmode = d_fmode;
                let mut arg_flags = d_flags;
                let mut arg_note_n_frames: CUdeviceptr = 0;
                let mut arg_out = d_out;
                let mut arg_batch = batch_size as i32;
                let mut arg_max_frames = max_frames as i32;
                let mut arg_spf = spf as i32;
                let mut arg_n_out = n_out_samples as i32;
                let mut arg_sr_hz = sr;
                let mut arg_aa = if aa_decimation { 1i32 } else { 0i32 };
                let mut arg_dry_note_stride = 0i32; // 1 dry -> N filters fan-out
                let mut arg_dry_sample_stride = 1i32;
                let mut arg_out_note_stride = n_out_samples as i32;
                let mut arg_out_sample_stride = 1i32;

                let mut params: [*mut c_void; 20] = [
                    (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_dry) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_dry_indices) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_flags) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_note_n_frames) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_batch) as *mut i32 as *mut c_void,
                    (&mut arg_max_frames) as *mut i32 as *mut c_void,
                    (&mut arg_spf) as *mut i32 as *mut c_void,
                    (&mut arg_n_out) as *mut i32 as *mut c_void,
                    (&mut arg_sr_hz) as *mut u32 as *mut c_void,
                    (&mut arg_aa) as *mut i32 as *mut c_void,
                    (&mut arg_dry_note_stride) as *mut i32 as *mut c_void,
                    (&mut arg_dry_sample_stride) as *mut i32 as *mut c_void,
                    (&mut arg_out_note_stride) as *mut i32 as *mut c_void,
                    (&mut arg_out_sample_stride) as *mut i32 as *mut c_void,
                ];

                let block_dim = optimal_filter_block_dim(batch_size);
                let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;

                api.check(
                    "cuLaunchKernel(resid_fp_apply_filter)",
                    (api.cu_launch_kernel)(
                        kernel_fn,
                        grid_dim,
                        1,
                        1,
                        block_dim,
                        1,
                        1,
                        0,
                        std::ptr::null_mut(),
                        params.as_mut_ptr(),
                        std::ptr::null_mut(),
                    ),
                )?;
                api.check("cuCtxSynchronize", (api.cu_ctx_synchronize)())?;
                api.check(
                    "cuMemcpyDtoH_v2(out)",
                    (api.cu_memcpy_dtoh)(
                        inner.host_scratch.out_flat.as_mut_ptr() as *mut c_void,
                        d_out,
                        total_out * std::mem::size_of::<f32>(),
                    ),
                )?;
            }

            let out_flat = &inner.host_scratch.out_flat;
            let mut wavs = Vec::with_capacity(batch_size);
            for i in 0..batch_size {
                let start = i * n_out_samples;
                wavs.push(out_flat[start..start + n_out_samples].to_vec());
            }
            Ok(wavs)
        }
    }
}

#[cfg(windows)]
pub use win_backend::CudaResidEngine;

// ============================================================================
// Portable Non-Windows Stub (Seamless CPU Fallback)
// ============================================================================

#[cfg(not(windows))]
mod stub_backend {
    use super::*;

    pub struct CudaResidEngine;

    impl CudaResidEngine {
        pub fn try_init() -> Option<Self> {
            None
        }

        pub fn device_name(&self) -> &str {
            ""
        }

        pub fn sm_major(&self) -> i32 {
            0
        }

        pub fn sm_minor(&self) -> i32 {
            0
        }

        pub fn multiprocessor_count(&self) -> i32 {
            0
        }

        pub fn render_fused_batch(
            &self,
            _jobs: &[GpuNoteJob],
            _n_frames: usize,
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn render_fused_batch_ex(
            &self,
            _jobs: &[GpuNoteJob],
            _n_frames: usize,
            _samples_per_frame: usize,
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
            _peak_norm: bool,
        ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_batch(
            &self,
            _dry_wav: &[f32],
            _n_frames: usize,
            _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_batch_ex(
            &self,
            _dry_wav: &[f32],
            _n_frames: usize,
            _samples_per_frame: usize,
            _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
            _trim_test_f0: bool,
            _peak_norm: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }
    }
}

#[cfg(not(windows))]
pub use stub_backend::CudaResidEngine;

// ============================================================================
// Tests (RTX 4090 Detection + CPU-Parity Verification)
// ============================================================================

#[cfg(test)]
mod tests {
    #[cfg(not(windows))]
    #[test]
    fn test_non_windows_cpu_fallback() {
        use super::*;
        assert!(global_cuda_engine().is_none());
        assert_eq!(cuda_batch_threshold(), 384);
    }

    #[cfg(windows)]
    mod win_tests {
        use super::super::*;
        use crate::sid_model::{
            gt2_note_to_freq_word, FastGt2SidRenderer, FilterSpec, SidGenome, PAL_FPS,
        };

    fn max_abs_diff(a: &[f32], b: &[f32]) -> f32 {
        assert_eq!(a.len(), b.len(), "length mismatch: {} vs {}", a.len(), b.len());
        a.iter()
            .zip(b.iter())
            .map(|(&x, &y)| (x - y).abs())
            .fold(0.0f32, f32::max)
    }

    fn build_static_filter_frames(
        fs: Option<&FilterSpec>,
        is_6581: bool,
        n_frames: usize,
    ) -> (Vec<u8>, Vec<u8>, Vec<u8>, bool) {
        let Some(f) = fs else {
            return (
                vec![0xFF; n_frames],
                vec![0; n_frames],
                vec![0x90; n_frames],
                false,
            );
        };
        if f.filt_enabled == 0 {
            return (
                vec![0xFF; n_frames],
                vec![0; n_frames],
                vec![0x90; n_frames],
                false,
            );
        }
        let voice_filtered = (f.filt_voice_mask & 0x01) != 0;
        if !voice_filtered {
            return (
                vec![0xFF; n_frames],
                vec![0; n_frames],
                vec![0x90; n_frames],
                false,
            );
        }
        let mut f_mode = f.filt_mode & 0xF0;
        if (f_mode & 0x70) == 0 {
            f_mode = 0x90;
        } else {
            f_mode |= 0x80;
        }
        let f_res = f.filt_res.min(15);
        let cut_floor = if is_6581 { 0x34 } else { 0x0C };
        let f_cut = f.filt_cutoff.clamp(cut_floor, 0xF4);
        (
            vec![f_cut; n_frames],
            vec![f_res; n_frames],
            vec![f_mode; n_frames],
            true,
        )
    }

    fn build_simple_genome_and_job(
        wave: u8,
        firstwave: u8,
        ad: u8,
        sr_adsr: u8,
        pw: u16,
        midi_pitch: i32,
        gate_sec: f64,
        ring_mod_ratio: f32,
        filter: Option<&FilterSpec>,
        is_6581: bool,
        trim_test_f0: bool,
    ) -> (SidGenome, GpuNoteJob, usize) {
        let mut g = SidGenome::default();
        g.ad = ad;
        g.sr = sr_adsr;
        g.gatetimer = 0x02;
        g.firstwave = firstwave;
        g.role_ch = 0;
        g.has_vib = 0;
        g.vibdelay = 0;
        g.wt_len = 1;
        g.wt_loop = -1;
        g.wt_wave[0] = wave;
        g.wt_note[0] = 0x00;
        g.pt_init = pw & 0x0FFF;
        g.pt_att_ticks = 0;
        g.pt_att_delta = 0;
        g.pt_lfo_ticks = 0;
        g.pt_lfo_speed = 0;
        g.ring_mod_ratio = ring_mod_ratio;

        let total_sec = gate_sec + 0.45;
        let n_frames = ((total_sec * PAL_FPS).round() as usize).max(6);
        let gt_val = (g.gatetimer & 0x3F) as usize;
        let has_test_f0 = firstwave < 0xFE && (firstwave & 0x08) != 0;
        let raw_gate_frames = ((gate_sec * PAL_FPS).round() as usize).max(3);
        let eff_gate_frames = raw_gate_frames.saturating_sub(gt_val).max(2);
        let gate_frames = eff_gate_frames + if trim_test_f0 && has_test_f0 { 1 } else { 0 };

        let c_note = (midi_pitch - 12).clamp(0, 95);
        let freq_word = gt2_note_to_freq_word(c_note);

        let mut frame_ctrl = vec![0u8; n_frames];
        let frame_freq = vec![freq_word; n_frames];
        let frame_pw = vec![g.pt_init; n_frames];
        let frame_ad = vec![ad; n_frames];
        let frame_sr = vec![sr_adsr; n_frames];

        for f in 0..n_frames {
            let gate_mask = if f >= gate_frames { 0xFEu8 } else { 0xFFu8 };
            if f == 0 && firstwave < 0xFE && firstwave > 0 {
                frame_ctrl[f] = firstwave & gate_mask;
            } else {
                frame_ctrl[f] = wave & gate_mask;
            }
        }

        let (frame_cut, frame_res, frame_fmode, voice_is_filtered) =
            build_static_filter_frames(filter, is_6581, n_frames);

        let job = GpuNoteJob {
            frame_ctrl,
            frame_freq,
            frame_pw,
            frame_ad,
            frame_sr,
            frame_cut,
            frame_res,
            frame_fmode,
            voice_is_filtered,
            trim_test_f0: trim_test_f0 && has_test_f0,
            ring_mod_ratio,
        };
        (g, job, n_frames)
    }

    #[test]
    fn test_global_cuda_engine_detects_gpu() {
        let eng = global_cuda_engine()
            .expect("Expected global_cuda_engine() to initialize RTX 4090 / SM >= 7.0 CUDA GPU");
        assert!(eng.sm_major() >= 7, "SM major {} < 7", eng.sm_major());
        assert!(!eng.device_name().is_empty());
        assert_eq!(cuda_batch_threshold(), 384);
        eprintln!(
            "CUDA engine ready: {} (SM {}.{}, {} SMs)",
            eng.device_name(),
            eng.sm_major(),
            eng.sm_minor(),
            eng.multiprocessor_count()
        );
    }

    #[test]
    fn test_render_fused_batch_parity_8580_6581_sync_ringmod_aa() {
        let eng = global_cuda_engine().expect("CUDA GPU required for parity test");
        let gate_sec = 0.75;
        let sample_rate = 48_000u32;

        // 1. 8580 batch @ 48kHz 4x AA: Pulse unfiltered, Saw LP filtered, Sync+Ringmod BP+LP, Test-bit trim_f0
        let f_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x58,
            filt_res: 6,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let f_bp_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xB0,
            filt_cutoff: 0x70,
            filt_res: 10,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };

        let cases_8580 = [
            ("8580 Pulse unfiltered", 0x41u8, 0xFFu8, 0x09u8, 0x88u8, 0x0580u16, 60, 1.498f32, None, false),
            ("8580 Saw LP", 0x21, 0xFF, 0x18, 0xA6, 0x0800, 55, 1.498, Some(f_lp), false),
            ("8580 Sync+Ringmod BP+LP", 0x57, 0xFF, 0x0A, 0x48, 0x0480, 64, 1.498, Some(f_bp_lp), false),
            ("8580 Test-bit trim_f0", 0x61, 0x09, 0x18, 0xA6, 0x0600, 62, 1.498, Some(f_lp), true),
        ];

        let cpu_8580 = FastGt2SidRenderer::new(sample_rate, false, 1);
        let spf = cpu_8580.samples_per_frame;
        let mut jobs_8580 = Vec::new();
        let mut cpu_wavs_8580 = Vec::new();
        let mut n_frames_common = 0usize;

        for &(_label, wave, fw, ad, sr_a, pw, pitch, rm, filt, trim_f0) in &cases_8580 {
            let (g, job, nf) = build_simple_genome_and_job(
                wave,
                fw,
                ad,
                sr_a,
                pw,
                pitch,
                gate_sec,
                rm,
                filt.as_ref(),
                false,
                trim_f0,
            );
            n_frames_common = nf;
            let (cpu_w, _) = cpu_8580.synthesize_genome_ex(
                &g,
                pitch,
                gate_sec,
                1.0,
                1,
                filt.as_ref(),
                trim_f0,
                true,
            );
            jobs_8580.push(job);
            cpu_wavs_8580.push(cpu_w);
        }

        let n_out = n_frames_common * spf;
        let gpu_wavs_8580 = eng
            .render_fused_batch(&jobs_8580, n_frames_common, n_out, sample_rate, false, true)
            .expect("CUDA 8580 fused batch failed");

        for (i, (label, ..)) in cases_8580.iter().enumerate() {
            let err = max_abs_diff(&gpu_wavs_8580[i], &cpu_wavs_8580[i]);
            assert!(
                err <= 2e-5,
                "8580 parity mismatch for {label}: max_abs_err = {err:.3e} (> 2e-5)"
            );
        }

        // 2. 6581 batch @ 48kHz 4x AA: High-Q LP + Sync+Ringmod HP + Unfiltered Saw
        let f_6581_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x78,
            filt_res: 12,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let f_6581_hp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x70,
            filt_res: 8,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let cases_6581 = [
            ("6581 Pulse High-Q LP", 0x41u8, 0xFFu8, 0x07u8, 0x96u8, 0x0400u16, 58, 1.498f32, Some(f_6581_lp), false),
            ("6581 Sync+Ringmod HP", 0x17, 0xFF, 0x09, 0x88, 0x0580, 65, 2.01, Some(f_6581_hp), false),
            ("6581 Saw unfiltered", 0x21, 0xFF, 0x09, 0x88, 0x0580, 60, 1.498, None, false),
        ];

        let cpu_6581 = FastGt2SidRenderer::new(sample_rate, true, 1);
        let mut jobs_6581 = Vec::new();
        let mut cpu_wavs_6581 = Vec::new();

        for &(_label, wave, fw, ad, sr_a, pw, pitch, rm, filt, trim_f0) in &cases_6581 {
            let (g, job, nf) = build_simple_genome_and_job(
                wave,
                fw,
                ad,
                sr_a,
                pw,
                pitch,
                gate_sec,
                rm,
                filt.as_ref(),
                true,
                trim_f0,
            );
            assert_eq!(nf, n_frames_common);
            let (cpu_w, _) = cpu_6581.synthesize_genome_ex(
                &g,
                pitch,
                gate_sec,
                1.0,
                1,
                filt.as_ref(),
                trim_f0,
                true,
            );
            jobs_6581.push(job);
            cpu_wavs_6581.push(cpu_w);
        }

        let gpu_wavs_6581 = eng
            .render_fused_batch(&jobs_6581, n_frames_common, n_out, sample_rate, true, true)
            .expect("CUDA 6581 fused batch failed");

        for (i, (label, ..)) in cases_6581.iter().enumerate() {
            let err = max_abs_diff(&gpu_wavs_6581[i], &cpu_wavs_6581[i]);
            assert!(
                err <= 2e-5,
                "6581 parity mismatch for {label}: max_abs_err = {err:.3e} (> 2e-5)"
            );
        }

        // 3. Non-AA mode (22050 Hz, aa_decimation = false)
        let cpu_22k = FastGt2SidRenderer::new(22_050, false, 1);
        let n_out_22k = n_frames_common * cpu_22k.samples_per_frame;
        let (g_22k, job_22k, _) = build_simple_genome_and_job(
            0x57,
            0xFF,
            0x0A,
            0x48,
            0x0480,
            60,
            gate_sec,
            1.498,
            Some(&f_bp_lp),
            false,
            false,
        );
        let (cpu_w_22k, _) = cpu_22k.synthesize_genome_ex(
            &g_22k,
            60,
            gate_sec,
            1.0,
            1,
            Some(&f_bp_lp),
            false,
            false,
        );
        let gpu_w_22k = eng
            .render_fused_batch(&[job_22k], n_frames_common, n_out_22k, 22_050, false, false)
            .expect("CUDA 22kHz no-AA batch failed");
        let err_22k = max_abs_diff(&gpu_w_22k[0], &cpu_w_22k);
        assert!(
            err_22k <= 2e-5,
            "22050Hz no-AA parity mismatch: max_abs_err = {err_22k:.3e}"
        );
    }

    #[test]
    fn test_apply_filter_grid_batch_parity_64_specs() {
        let eng = global_cuda_engine().expect("CUDA GPU required for filter grid parity test");
        let sample_rate = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sample_rate, false, 1);

        let mut genome = SidGenome::default();
        genome.wt_len = 1;
        genome.wt_wave[0] = 0x57;
        genome.ring_mod_ratio = 1.498;
        genome.pt_init = 0x0480;
        genome.ad = 0x0A;
        genome.sr = 0x68;

        let (dry_wav, n_frames, _has_t0, _env_peak) =
            renderer.synthesize_prefilter_dry_ex(&genome, 60, 0.70, 1.0, 1, false, true);
        let n_out_samples = dry_wav.len() / 4;

        let mut specs: Vec<FilterSpec> = Vec::with_capacity(64);
        let modes = [0x90u8, 0xA0, 0xB0, 0xC0];
        for i in 0..64 {
            if i == 63 {
                specs.push(FilterSpec {
                    filt_enabled: 0,
                    ..FilterSpec::default()
                });
            } else {
                specs.push(FilterSpec {
                    filt_enabled: 1,
                    filt_mode: modes[i % modes.len()],
                    filt_cutoff: (0x18 + (i / 4) * 12).min(0xE8) as u8,
                    filt_res: ((i * 3) % 15) as u8,
                    filt_voice_mask: 0x01,
                    ..FilterSpec::default()
                });
            }
        }

        let filter_frames: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = specs
            .iter()
            .map(|fs| build_static_filter_frames(Some(fs), false, n_frames))
            .collect();

        let gpu_outs = eng
            .apply_filter_grid_batch(
                &dry_wav,
                n_frames,
                &filter_frames,
                n_out_samples,
                sample_rate,
                false,
                true,
            )
            .expect("CUDA apply_filter_grid_batch failed");
        assert_eq!(gpu_outs.len(), 64);

        let mut worst_err = 0.0f32;
        for (i, fs) in specs.iter().enumerate() {
            let cpu_out = renderer.apply_filter_to_dry_ex(
                &dry_wav,
                n_frames,
                false,
                Some(fs),
                0,
                false,
                true,
            );
            let err = max_abs_diff(&gpu_outs[i], &cpu_out);
            if err > worst_err {
                worst_err = err;
            }
            assert!(
                err <= 2e-5,
                "Filter grid spec #{i} parity mismatch: max_abs_err = {err:.3e} (> 2e-5)"
            );
        }
        eprintln!("64-spec 8580 filter grid parity PASS (worst max_abs_err = {worst_err:.2e})");

        // Also verify 6581 filter grid path (uses resid_fp_apply_filter_batch)
        let renderer_6581 = FastGt2SidRenderer::new(sample_rate, true, 1);
        let (dry_6581, nf_6581, _, _) =
            renderer_6581.synthesize_prefilter_dry_ex(&genome, 60, 0.55, 1.0, 1, false, true);
        let n_out_6581 = dry_6581.len() / 4;
        let specs_6581: Vec<FilterSpec> = (0..8)
            .map(|i| FilterSpec {
                filt_enabled: 1,
                filt_mode: modes[i % modes.len()],
                filt_cutoff: (0x38 + i * 0x16) as u8,
                filt_res: (i * 2).min(15) as u8,
                filt_voice_mask: 0x01,
                ..FilterSpec::default()
            })
            .collect();
        let ff_6581: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = specs_6581
            .iter()
            .map(|fs| build_static_filter_frames(Some(fs), true, nf_6581))
            .collect();
        let gpu_6581 = eng
            .apply_filter_grid_batch(
                &dry_6581,
                nf_6581,
                &ff_6581,
                n_out_6581,
                sample_rate,
                true,
                true,
            )
            .expect("CUDA 6581 apply_filter_grid_batch failed");
        for (i, fs) in specs_6581.iter().enumerate() {
            let cpu_out = renderer_6581.apply_filter_to_dry_ex(
                &dry_6581,
                nf_6581,
                false,
                Some(fs),
                0,
                false,
                true,
            );
            let err = max_abs_diff(&gpu_6581[i], &cpu_out);
            assert!(
                err <= 2e-5,
                "6581 filter grid spec #{i} parity mismatch: max_abs_err = {err:.3e}"
            );
        }
    }

    #[test]
    fn test_multithreaded_cuda_context_safety() {
        let eng = global_cuda_engine().expect("CUDA GPU required for thread safety test");
        let f_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x60,
            filt_res: 7,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let (g, job, nf) = build_simple_genome_and_job(
            0x21,
            0xFF,
            0x09,
            0x88,
            0x0580,
            60,
            0.40,
            1.498,
            Some(&f_lp),
            false,
            false,
        );
        let cpu = FastGt2SidRenderer::new(48_000, false, 1);
        let n_out = nf * cpu.samples_per_frame;
        let (cpu_ref, _) = cpu.synthesize_genome_ex(&g, 60, 0.40, 1.0, 1, Some(&f_lp), false, true);

        std::thread::scope(|s| {
            for _ in 0..4 {
                let job_c = job.clone();
                let cpu_c = &cpu_ref;
                s.spawn(move || {
                    let out = eng
                        .render_fused_batch(&[job_c], nf, n_out, 48_000, false, true)
                        .expect("Concurrent CUDA render failed");
                    assert!(max_abs_diff(&out[0], cpu_c) <= 2e-5);
                });
            }
        });
    }
    }
}
