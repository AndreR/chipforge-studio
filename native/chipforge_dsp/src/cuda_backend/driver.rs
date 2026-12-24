use super::*;
use std::ffi::{c_void, CStr, OsString};
use std::os::windows::ffi::OsStringExt;
use std::path::PathBuf;

pub type CUresult = i32;
pub type CUdevice = i32;
pub type CUcontext = *mut c_void;
pub type CUmodule = *mut c_void;
pub type CUfunction = *mut c_void;
#[inline]
pub(super) fn cuda_trace_enabled() -> bool {
    static TRACE: Lazy<bool> = Lazy::new(|| {
        std::env::var("CHIPFORGE_CUDA_TRACE")
            .ok()
            .map(|v| {
                let t = v.trim();
                t == "1" || t.eq_ignore_ascii_case("true")
            })
            .unwrap_or(false)
    });
    *TRACE
}

pub type CUstream = *mut c_void;
pub type CUmemoryPool = *mut c_void;
pub type CUdeviceptr = u64;

pub(super) const CUDA_SUCCESS: CUresult = 0;
pub(super) const CUDA_ERROR_OUT_OF_MEMORY: CUresult = 2;
pub(super) const CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT: i32 = 16;
pub(super) const CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR: i32 = 75;
pub(super) const CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR: i32 = 76;
pub(super) const CU_DEVICE_ATTRIBUTE_MEMORY_POOLS_SUPPORTED: i32 = 115;
pub(super) const CU_MEMPOOL_ATTR_RELEASE_THRESHOLD: i32 = 4;
pub(super) const CU_STREAM_NON_BLOCKING: u32 = 1;
pub(super) const NUM_CUDA_STREAMS: usize = 8;

const GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT: u32 = 0x0000_0002;
const GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS: u32 = 0x0000_0004;

#[link(name = "kernel32")]
extern "system" {
    fn LoadLibraryA(lp_lib_file_name: *const u8) -> *mut c_void;
    fn GetProcAddress(h_module: *mut c_void, lp_proc_name: *const u8) -> *mut c_void;
    pub(super) fn FreeLibrary(h_lib_module: *mut c_void) -> i32;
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
type FnCuMemGetInfoV2 =
    unsafe extern "system" fn(free: *mut usize, total: *mut usize) -> CUresult;
type FnCuMemHostAlloc =
    unsafe extern "system" fn(pp: *mut *mut c_void, bytesize: usize, flags: u32) -> CUresult;
type FnCuMemFreeHost = unsafe extern "system" fn(p: *mut c_void) -> CUresult;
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
type FnCuFuncSetAttribute =
    unsafe extern "system" fn(hfunc: CUfunction, attrib: i32, value: i32) -> CUresult;
type FnCuGetErrorName =
    unsafe extern "system" fn(error: CUresult, p_str: *mut *const i8) -> CUresult;
type FnCuStreamCreate =
    unsafe extern "system" fn(ph_stream: *mut CUstream, flags: u32) -> CUresult;
type FnCuStreamDestroyV2 = unsafe extern "system" fn(h_stream: CUstream) -> CUresult;
type FnCuStreamSynchronize = unsafe extern "system" fn(h_stream: CUstream) -> CUresult;
type FnCuMemcpyHtoDAsyncV2 = unsafe extern "system" fn(
    dst_device: CUdeviceptr,
    src_host: *const c_void,
    byte_count: usize,
    h_stream: CUstream,
) -> CUresult;
type FnCuMemcpyDtoHAsyncV2 = unsafe extern "system" fn(
    dst_host: *mut c_void,
    src_device: CUdeviceptr,
    byte_count: usize,
    h_stream: CUstream,
) -> CUresult;
type FnCuDeviceGetDefaultMemPool =
    unsafe extern "system" fn(pool_out: *mut CUmemoryPool, dev: CUdevice) -> CUresult;
type FnCuMemPoolSetAttribute =
    unsafe extern "system" fn(pool: CUmemoryPool, attr: i32, value: *mut c_void) -> CUresult;
type FnCuMemPoolTrimTo =
    unsafe extern "system" fn(pool: CUmemoryPool, min_bytes_to_keep: usize) -> CUresult;
type FnCuMemAllocAsync =
    unsafe extern "system" fn(dptr: *mut CUdeviceptr, bytesize: usize, h_stream: CUstream) -> CUresult;
type FnCuMemFreeAsync =
    unsafe extern "system" fn(dptr: CUdeviceptr, h_stream: CUstream) -> CUresult;

pub(super) const CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT: i32 = 9;

pub(super) struct CudaDriverApi {
    pub(super) hmodule: *mut c_void,
    pub(super) cu_init: FnCuInit,
    pub(super) cu_device_get_count: FnCuDeviceGetCount,
    pub(super) cu_device_get: FnCuDeviceGet,
    pub(super) cu_device_get_name: FnCuDeviceGetName,
    pub(super) cu_device_get_attribute: FnCuDeviceGetAttribute,
    pub(super) cu_ctx_create: FnCuCtxCreateV2,
    pub(super) cu_ctx_set_current: FnCuCtxSetCurrent,
    pub(super) cu_ctx_destroy: FnCuCtxDestroyV2,
    pub(super) cu_module_load_data: FnCuModuleLoadData,
    pub(super) cu_module_unload: Option<FnCuModuleUnload>,
    pub(super) cu_module_get_function: FnCuModuleGetFunction,
    pub(super) cu_mem_alloc: FnCuMemAllocV2,
    pub(super) cu_mem_free: FnCuMemFreeV2,
    pub(super) cu_mem_get_info: Option<FnCuMemGetInfoV2>,
    pub(super) cu_mem_host_alloc: Option<FnCuMemHostAlloc>,
    pub(super) cu_mem_free_host: Option<FnCuMemFreeHost>,
    pub(super) cu_memcpy_htod: FnCuMemcpyHtoDV2,
    pub(super) cu_memcpy_dtoh: FnCuMemcpyDtoHV2,
    pub(super) cu_launch_kernel: FnCuLaunchKernel,
    pub(super) cu_ctx_synchronize: FnCuCtxSynchronize,
    pub(super) cu_func_set_attribute: Option<FnCuFuncSetAttribute>,
    pub(super) cu_get_error_name: Option<FnCuGetErrorName>,
    pub(super) cu_stream_create: Option<FnCuStreamCreate>,
    pub(super) cu_stream_destroy: Option<FnCuStreamDestroyV2>,
    pub(super) cu_stream_synchronize: Option<FnCuStreamSynchronize>,
    pub(super) cu_memcpy_htod_async: Option<FnCuMemcpyHtoDAsyncV2>,
    pub(super) cu_memcpy_dtoh_async: Option<FnCuMemcpyDtoHAsyncV2>,
    pub(super) cu_device_get_default_mem_pool: Option<FnCuDeviceGetDefaultMemPool>,
    pub(super) cu_mem_pool_set_attribute: Option<FnCuMemPoolSetAttribute>,
    pub(super) cu_mem_pool_trim_to: Option<FnCuMemPoolTrimTo>,
    pub(super) cu_mem_alloc_async: Option<FnCuMemAllocAsync>,
    pub(super) cu_mem_free_async: Option<FnCuMemFreeAsync>,
}

impl CudaDriverApi {
    pub(super) unsafe fn load() -> Option<Self> {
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
            cu_mem_get_info: load_opt!("cuMemGetInfo_v2", FnCuMemGetInfoV2),
            cu_mem_host_alloc: load_opt!("cuMemHostAlloc", FnCuMemHostAlloc),
            cu_mem_free_host: load_opt!("cuMemFreeHost", FnCuMemFreeHost),
            cu_memcpy_htod: load_req!("cuMemcpyHtoD_v2", FnCuMemcpyHtoDV2),
            cu_memcpy_dtoh: load_req!("cuMemcpyDtoH_v2", FnCuMemcpyDtoHV2),
            cu_launch_kernel: load_req!("cuLaunchKernel", FnCuLaunchKernel),
            cu_ctx_synchronize: load_req!("cuCtxSynchronize", FnCuCtxSynchronize),
            cu_func_set_attribute: load_opt!("cuFuncSetAttribute", FnCuFuncSetAttribute),
            cu_get_error_name: load_opt!("cuGetErrorName", FnCuGetErrorName),
            cu_stream_create: load_opt!("cuStreamCreate", FnCuStreamCreate),
            cu_stream_destroy: load_opt!("cuStreamDestroy_v2", FnCuStreamDestroyV2),
            cu_stream_synchronize: load_opt!("cuStreamSynchronize", FnCuStreamSynchronize),
            cu_memcpy_htod_async: load_opt!("cuMemcpyHtoDAsync_v2", FnCuMemcpyHtoDAsyncV2),
            cu_memcpy_dtoh_async: load_opt!("cuMemcpyDtoHAsync_v2", FnCuMemcpyDtoHAsyncV2),
            cu_device_get_default_mem_pool: load_opt!("cuDeviceGetDefaultMemPool", FnCuDeviceGetDefaultMemPool),
            cu_mem_pool_set_attribute: load_opt!("cuMemPoolSetAttribute", FnCuMemPoolSetAttribute),
            cu_mem_pool_trim_to: load_opt!("cuMemPoolTrimTo", FnCuMemPoolTrimTo),
            cu_mem_alloc_async: load_opt!("cuMemAllocAsync", FnCuMemAllocAsync),
            cu_mem_free_async: load_opt!("cuMemFreeAsync", FnCuMemFreeAsync),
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
    pub(super) fn check(&self, op: &str, code: CUresult) -> Result<(), String> {
        if code == CUDA_SUCCESS {
            Ok(())
        } else {
            Err(self.format_err(op, code))
        }
    }
}

/// Shared RAII allocator state so `OwnedGpuBuf` can safely reclaim VRAM from `Drop`
/// on any thread without leaking `retired_*_bufs` or touching a destroyed CUDA context.
pub(super) struct GpuAllocator {
    pub(super) ctx: CUcontext,
    pub(super) pool: Option<CUmemoryPool>,
    /// Guards CUDA context + `nvcuda.dll` lifetime against concurrent `OwnedGpuBuf::drop`.
    pub(super) lifecycle: std::sync::RwLock<bool>,
    pub(super) cu_ctx_set_current: FnCuCtxSetCurrent,
    pub(super) cu_mem_alloc: FnCuMemAllocV2,
    pub(super) cu_mem_free: FnCuMemFreeV2,
    pub(super) cu_mem_get_info: Option<FnCuMemGetInfoV2>,
    pub(super) cu_mem_pool_trim_to: Option<FnCuMemPoolTrimTo>,
    pub(super) cu_mem_alloc_async: Option<FnCuMemAllocAsync>,
    pub(super) cu_mem_free_async: Option<FnCuMemFreeAsync>,
    pub(super) cu_get_error_name: Option<FnCuGetErrorName>,
}

unsafe impl Send for GpuAllocator {}
unsafe impl Sync for GpuAllocator {}

impl GpuAllocator {
    pub(super) fn new(api: &CudaDriverApi, ctx: CUcontext, pool: Option<CUmemoryPool>) -> Self {
        Self {
            ctx,
            pool,
            lifecycle: std::sync::RwLock::new(true),
            cu_ctx_set_current: api.cu_ctx_set_current,
            cu_mem_alloc: api.cu_mem_alloc,
            cu_mem_free: api.cu_mem_free,
            cu_mem_get_info: api.cu_mem_get_info,
            cu_mem_pool_trim_to: api.cu_mem_pool_trim_to,
            cu_mem_alloc_async: api.cu_mem_alloc_async,
            cu_mem_free_async: api.cu_mem_free_async,
            cu_get_error_name: api.cu_get_error_name,
        }
    }

    #[inline]
    pub(super) fn supports_stream_pool(&self) -> bool {
        self.pool.is_some()
            && self.cu_mem_alloc_async.is_some()
            && self.cu_mem_free_async.is_some()
    }

    pub(super) fn query_mem_info(&self) -> Option<(usize, usize)> {
        let alive = self.lifecycle.read().ok()?;
        if !*alive {
            return None;
        }
        let get_info = self.cu_mem_get_info?;
        let mut free_b: usize = 0;
        let mut total_b: usize = 0;
        unsafe {
            let _ = (self.cu_ctx_set_current)(self.ctx);
            if get_info(&mut free_b, &mut total_b) == CUDA_SUCCESS && total_b > 0 {
                Some((free_b, total_b))
            } else {
                None
            }
        }
    }

    /// True when real free physical VRAM falls below OS/driver headroom relative to total GPU memory.
    /// Avoids arbitrary fixed GB caps while preventing Windows WDDM PCIe thrashing.
    pub(super) fn is_under_pressure(&self, extra_bytes: usize) -> bool {
        let Some((free_b, total_b)) = self.query_mem_info() else {
            return false;
        };
        let headroom = (total_b / 10).max(256 * 1024 * 1024);
        free_b < headroom.saturating_add(extra_bytes)
    }

    pub(super) fn trim_pool_to_zero(&self) {
        let Ok(alive) = self.lifecycle.read() else {
            return;
        };
        if !*alive {
            return;
        }
        if let (Some(pool), Some(trim)) = (self.pool, self.cu_mem_pool_trim_to) {
            unsafe {
                let _ = (self.cu_ctx_set_current)(self.ctx);
                let _ = trim(pool, 0);
            }
        }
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

    /// Allocates a persistent/cross-stream RAII VRAM buffer (`cuMemAlloc_v2`),
    /// optionally invoking `on_oom` once to reclaim idle memory before retrying.
    pub(super) fn alloc_owned(
        self: &std::sync::Arc<Self>,
        min_bytes: usize,
        on_oom: Option<&dyn Fn()>,
    ) -> Result<OwnedGpuBuf, String> {
        let need = min_bytes.max(1);
        let mut ptr: CUdeviceptr = 0;
        let mut res = unsafe {
            let _ = (self.cu_ctx_set_current)(self.ctx);
            (self.cu_mem_alloc)(&mut ptr, need)
        };
        if res == CUDA_ERROR_OUT_OF_MEMORY {
            if let Some(reclaim) = on_oom {
                reclaim();
            }
            self.trim_pool_to_zero();
            res = unsafe {
                let _ = (self.cu_ctx_set_current)(self.ctx);
                (self.cu_mem_alloc)(&mut ptr, need)
            };
        }
        if res != CUDA_SUCCESS {
            return Err(self.format_err("cuMemAlloc_v2", res));
        }
        Ok(OwnedGpuBuf {
            ptr,
            cap_bytes: need,
            alloc: std::sync::Arc::clone(self),
        })
    }

    /// Allocates a transient VRAM buffer from the CUDA stream-ordered pool when supported
    /// (falling back to `cuMemAlloc_v2`). Safe for cross-stream handoff after stream sync
    /// because `OwnedGpuBuf::drop` frees via `cuMemFree_v2`, which synchronizes with the pool.
    pub(super) fn alloc_pooled_owned(
        self: &std::sync::Arc<Self>,
        stream: CUstream,
        min_bytes: usize,
        on_oom: Option<&dyn Fn()>,
    ) -> Result<OwnedGpuBuf, String> {
        if let Some(alloc_async) = self.cu_mem_alloc_async {
            if self.pool.is_some() {
                let need = min_bytes.max(1);
                let mut ptr: CUdeviceptr = 0;
                let mut res = unsafe {
                    let _ = (self.cu_ctx_set_current)(self.ctx);
                    alloc_async(&mut ptr, need, stream)
                };
                if res == CUDA_ERROR_OUT_OF_MEMORY {
                    if let Some(reclaim) = on_oom {
                        reclaim();
                    }
                    self.trim_pool_to_zero();
                    res = unsafe {
                        let _ = (self.cu_ctx_set_current)(self.ctx);
                        alloc_async(&mut ptr, need, stream)
                    };
                }
                if res == CUDA_SUCCESS {
                    return Ok(OwnedGpuBuf {
                        ptr,
                        cap_bytes: need,
                        alloc: std::sync::Arc::clone(self),
                    });
                }
                return Err(self.format_err("cuMemAllocAsync", res));
            }
        }
        self.alloc_owned(min_bytes, on_oom)
    }
}

/// RAII device allocation freed immediately when the last owner (`Arc`) drops.
pub(crate) struct OwnedGpuBuf {
    pub(super) ptr: CUdeviceptr,
    pub(super) cap_bytes: usize,
    alloc: std::sync::Arc<GpuAllocator>,
}

unsafe impl Send for OwnedGpuBuf {}
unsafe impl Sync for OwnedGpuBuf {}

impl std::fmt::Debug for OwnedGpuBuf {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("OwnedGpuBuf")
            .field("ptr", &self.ptr)
            .field("cap_bytes", &self.cap_bytes)
            .finish()
    }
}

impl Drop for OwnedGpuBuf {
    fn drop(&mut self) {
        if self.ptr != 0 {
            if let Ok(alive) = self.alloc.lifecycle.read() {
                if *alive {
                    unsafe {
                        let _ = (self.alloc.cu_ctx_set_current)(self.alloc.ctx);
                        let _ = (self.alloc.cu_mem_free)(self.ptr);
                    }
                }
            }
            self.ptr = 0;
            self.cap_bytes = 0;
        }
    }
}

/// Single-stream reusable device scratch buffer backed by CUDA stream-ordered memory pools
/// when available (`cuMemAllocAsync` / `cuMemFreeAsync`), with adaptive high-water shrinking
/// and zero arbitrary global GB ceilings.
pub(super) struct GpuBuffer {
    pub(super) ptr: CUdeviceptr,
    pub(super) cap_bytes: usize,
    shrink_streak: u8,
    pool_stream: CUstream,
    alloc: Option<std::sync::Arc<GpuAllocator>>,
}

unsafe impl Send for GpuBuffer {}

impl GpuBuffer {
    pub(super) fn new_stream_scoped(
        stream: CUstream,
        alloc: std::sync::Arc<GpuAllocator>,
    ) -> Self {
        Self {
            ptr: 0,
            cap_bytes: 0,
            shrink_streak: 0,
            pool_stream: stream,
            alloc: Some(alloc),
        }
    }

    pub(super) fn ensure(&mut self, api: &CudaDriverApi, min_bytes: usize) -> Result<CUdeviceptr, String> {
        let need = min_bytes.max(1);

        // Adaptive shrinking: if capacity stayed > 4x larger than demand across 8 consecutive uses
        // (and above 16 MiB), release the oversized block back to the pool and right-size.
        const SHRINK_MIN_BYTES: usize = 16 * 1024 * 1024;
        if self.ptr != 0 && self.cap_bytes >= need {
            if self.cap_bytes > SHRINK_MIN_BYTES && need.saturating_mul(4) < self.cap_bytes {
                self.shrink_streak = self.shrink_streak.saturating_add(1);
                if self.shrink_streak < 8 {
                    return Ok(self.ptr);
                }
                self.shrink_streak = 0;
                unsafe {
                    self.free(api);
                }
            } else {
                self.shrink_streak = 0;
                return Ok(self.ptr);
            }
        }

        self.shrink_streak = 0;
        if self.ptr != 0 {
            unsafe {
                self.free(api);
            }
        }

        let use_pool = self
            .alloc
            .as_ref()
            .is_some_and(|a| a.supports_stream_pool());
        let mut new_ptr: CUdeviceptr = 0;
        let mut res = unsafe {
            if use_pool {
                if let Some(alloc_async) = api.cu_mem_alloc_async {
                    alloc_async(&mut new_ptr, need, self.pool_stream)
                } else {
                    (api.cu_mem_alloc)(&mut new_ptr, need)
                }
            } else {
                (api.cu_mem_alloc)(&mut new_ptr, need)
            }
        };
        if res == CUDA_ERROR_OUT_OF_MEMORY {
            if let Some(ref alloc) = self.alloc {
                alloc.trim_pool_to_zero();
            }
            res = unsafe {
                if use_pool {
                    if let Some(alloc_async) = api.cu_mem_alloc_async {
                        alloc_async(&mut new_ptr, need, self.pool_stream)
                    } else {
                        (api.cu_mem_alloc)(&mut new_ptr, need)
                    }
                } else {
                    (api.cu_mem_alloc)(&mut new_ptr, need)
                }
            };
        }
        api.check(
            if use_pool { "cuMemAllocAsync" } else { "cuMemAlloc_v2" },
            res,
        )?;
        self.ptr = new_ptr;
        self.cap_bytes = need;
        Ok(new_ptr)
    }

    pub(super) unsafe fn free(&mut self, api: &CudaDriverApi) {
        if self.ptr != 0 {
            let use_pool = self
                .alloc
                .as_ref()
                .is_some_and(|a| a.supports_stream_pool());
            if use_pool {
                if let Some(free_async) = api.cu_mem_free_async {
                    let _ = free_async(self.ptr, self.pool_stream);
                } else {
                    let _ = (api.cu_mem_free)(self.ptr);
                }
            } else {
                let _ = (api.cu_mem_free)(self.ptr);
            }
            self.ptr = 0;
            self.cap_bytes = 0;
            self.shrink_streak = 0;
        }
    }

    /// Synchronous free used when releasing idle slots before `cuMemPoolTrimTo(pool, 0)`.
    /// Returns the number of bytes actually freed (`0` if already empty).
    pub(super) unsafe fn free_sync(&mut self, api: &CudaDriverApi) -> usize {
        if self.ptr != 0 {
            let freed = self.cap_bytes;
            let _ = (api.cu_mem_free)(self.ptr);
            self.ptr = 0;
            self.cap_bytes = 0;
            self.shrink_streak = 0;
            freed
        } else {
            0
        }
    }
}

pub(super) struct PinnedFeatureBuf {
    pub(super) ptr: *mut GpuAudioFeatures,
    cap_elems: usize,
    is_pinned: bool,
    fallback: Vec<GpuAudioFeatures>,
}

impl Default for PinnedFeatureBuf {
    fn default() -> Self {
        Self {
            ptr: std::ptr::null_mut(),
            cap_elems: 0,
            is_pinned: false,
            fallback: Vec::new(),
        }
    }
}

impl PinnedFeatureBuf {
    pub(super) fn ensure(&mut self, api: &CudaDriverApi, elems: usize) -> &mut [GpuAudioFeatures] {
        let need = elems.max(1);
        if self.is_pinned && self.cap_elems >= need {
            return unsafe { std::slice::from_raw_parts_mut(self.ptr, elems) };
        }
        if let (Some(alloc), Some(free)) = (api.cu_mem_host_alloc, api.cu_mem_free_host) {
            if self.is_pinned && !self.ptr.is_null() {
                unsafe {
                    let _ = free(self.ptr as *mut c_void);
                }
                self.ptr = std::ptr::null_mut();
                self.cap_elems = 0;
                self.is_pinned = false;
            }
            let alloc_elems = need.next_power_of_two().max(64);
            let bytes = alloc_elems * std::mem::size_of::<GpuAudioFeatures>();
            let mut raw: *mut c_void = std::ptr::null_mut();
            if unsafe { alloc(&mut raw, bytes, 0) } == CUDA_SUCCESS && !raw.is_null() {
                self.ptr = raw as *mut GpuAudioFeatures;
                self.cap_elems = alloc_elems;
                self.is_pinned = true;
                return unsafe { std::slice::from_raw_parts_mut(self.ptr, elems) };
            }
        }
        if self.fallback.len() < elems {
            self.fallback.resize_with(elems, GpuAudioFeatures::default);
        }
        &mut self.fallback[..elems]
    }

    pub(super) unsafe fn trim_if_oversized(&mut self, api: &CudaDriverApi, max_bytes: usize) {
        if self.is_pinned
            && self
                .cap_elems
                .saturating_mul(std::mem::size_of::<GpuAudioFeatures>())
                > max_bytes
        {
            self.free(api);
        } else if self
            .fallback
            .capacity()
            .saturating_mul(std::mem::size_of::<GpuAudioFeatures>())
            > max_bytes
        {
            self.fallback = Vec::new();
        }
    }

    pub(super) unsafe fn free(&mut self, api: &CudaDriverApi) {
        if self.is_pinned && !self.ptr.is_null() {
            if let Some(free) = api.cu_mem_free_host {
                let _ = free(self.ptr as *mut c_void);
            }
            self.ptr = std::ptr::null_mut();
            self.cap_elems = 0;
            self.is_pinned = false;
        }
        self.fallback = Vec::new();
    }
}

/// Reusable page-locked host buffer (`cuMemHostAlloc`) with automatic pageable `Vec<T>` fallback.
/// Enables true async DMA on Windows WDDM instead of synchronous driver staging copies.
pub(super) struct PinnedHostBuf<T: Copy> {
    ptr: *mut T,
    len: usize,
    cap: usize,
    use_pinned: bool,
    fallback: Vec<T>,
}

unsafe impl<T: Copy + Send> Send for PinnedHostBuf<T> {}

impl<T: Copy> Default for PinnedHostBuf<T> {
    fn default() -> Self {
        Self {
            ptr: std::ptr::null_mut(),
            len: 0,
            cap: 0,
            use_pinned: false,
            fallback: Vec::new(),
        }
    }
}

impl<T: Copy> std::ops::Deref for PinnedHostBuf<T> {
    type Target = [T];
    #[inline]
    fn deref(&self) -> &[T] {
        if self.use_pinned && !self.ptr.is_null() {
            unsafe { std::slice::from_raw_parts(self.ptr, self.len) }
        } else {
            &self.fallback[..self.len.min(self.fallback.len())]
        }
    }
}

impl<T: Copy> std::ops::DerefMut for PinnedHostBuf<T> {
    #[inline]
    fn deref_mut(&mut self) -> &mut [T] {
        if self.use_pinned && !self.ptr.is_null() {
            unsafe { std::slice::from_raw_parts_mut(self.ptr, self.len) }
        } else {
            let n = self.len.min(self.fallback.len());
            &mut self.fallback[..n]
        }
    }
}

impl<T: Copy> PinnedHostBuf<T> {
    fn ensure_backing(&mut self, api: &CudaDriverApi, len: usize, fill: T, fill_all: bool) {
        if !self.ptr.is_null() && self.cap >= len {
            self.len = len;
            self.use_pinned = true;
            if fill_all && len > 0 {
                let s = unsafe { std::slice::from_raw_parts_mut(self.ptr, len) };
                s.fill(fill);
            }
            return;
        }
        if len > 0 {
            if let (Some(alloc), Some(free)) = (api.cu_mem_host_alloc, api.cu_mem_free_host) {
                let alloc_elems = len.next_power_of_two().max(64);
                if let Some(bytes) = alloc_elems.checked_mul(std::mem::size_of::<T>()) {
                    let mut raw: *mut c_void = std::ptr::null_mut();
                    // Allocate new pinned buffer BEFORE freeing old one so realloc failure never drops it.
                    if unsafe { alloc(&mut raw, bytes, 0) } == CUDA_SUCCESS && !raw.is_null() {
                        if !self.ptr.is_null() {
                            unsafe {
                                let _ = free(self.ptr as *mut c_void);
                            }
                        }
                        self.ptr = raw as *mut T;
                        self.cap = alloc_elems;
                        self.len = len;
                        self.use_pinned = true;
                        if fill_all {
                            let s = unsafe { std::slice::from_raw_parts_mut(self.ptr, len) };
                            s.fill(fill);
                        }
                        self.fallback = Vec::new();
                        return;
                    }
                }
            }
        }
        // Fallback path: keep any existing smaller pinned buffer intact for future smaller calls.
        self.use_pinned = false;
        self.fallback.resize(len, fill);
        if fill_all && len > 0 {
            self.fallback[..len].fill(fill);
        }
        self.len = len;
    }

    /// Ensures `len` elements without zero/fill memset over existing capacity.
    /// Safe only when the caller overwrites the entire `0..len` range (e.g. DMA outputs, packed frames).
    #[inline]
    pub(super) fn resize_pinned(&mut self, api: &CudaDriverApi, len: usize, fill: T) {
        self.ensure_backing(api, len, fill, false);
    }

    /// Ensures `len` elements and guarantees `0..len` is filled with `fill` on both pinned and fallback paths.
    #[inline]
    pub(super) fn resize_pinned_filled(&mut self, api: &CudaDriverApi, len: usize, fill: T) {
        self.ensure_backing(api, len, fill, true);
    }

    pub(super) unsafe fn trim_if_oversized(&mut self, api: &CudaDriverApi, max_bytes: usize) {
        if self.cap.saturating_mul(std::mem::size_of::<T>()) > max_bytes {
            self.free(api);
        } else if self.fallback.capacity().saturating_mul(std::mem::size_of::<T>()) > max_bytes {
            self.fallback = Vec::new();
            if !self.use_pinned {
                self.len = 0;
            }
        }
    }

    pub(super) unsafe fn free(&mut self, api: &CudaDriverApi) {
        if !self.ptr.is_null() {
            if let Some(free) = api.cu_mem_free_host {
                let _ = free(self.ptr as *mut c_void);
            }
            self.ptr = std::ptr::null_mut();
            self.cap = 0;
        }
        self.use_pinned = false;
        self.len = 0;
        self.fallback = Vec::new();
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

pub(super) fn load_ptx_image() -> Option<Vec<u8>> {
    if let Ok(env_path) = std::env::var("CHIPFORGE_CUDA_PTX") {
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
                        .join("chipforge_dsp")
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
                            .join("chipforge_dsp")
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
    candidates.push(PathBuf::from("native/chipforge_dsp/cuda/build/resid_fp_batch.ptx"));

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
