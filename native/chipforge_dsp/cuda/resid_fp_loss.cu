#pragma once

#include "resid_fp_types.h"
#include "resid_fp_twiddles.cuh"
#include <math.h>
#include <stdint.h>

// ============================================================================
// Complex & Math Helpers for Shared-Memory Bluestein FFT & Feature Extraction
// ============================================================================

__device__ __forceinline__ float2 c_make(float x, float y) {
    float2 r;
    r.x = x;
    r.y = y;
    return r;
}

__device__ __forceinline__ float2 c_add(float2 a, float2 b) {
    return c_make(a.x + b.x, a.y + b.y);
}

__device__ __forceinline__ float2 c_sub(float2 a, float2 b) {
    return c_make(a.x - b.x, a.y - b.y);
}

__device__ __forceinline__ float2 c_mul(float2 a, float2 b) {
    return c_make(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x);
}

__device__ __forceinline__ float warp_reduce_sum(float val) {
    #pragma unroll
    for (int offset = 16; offset > 0; offset >>= 1) {
        val += __shfl_down_sync(0xFFFFFFFFu, val, offset);
    }
    return val;
}

__device__ __forceinline__ float warp_reduce_max(float val) {
    #pragma unroll
    for (int offset = 16; offset > 0; offset >>= 1) {
        val = fmaxf(val, __shfl_down_sync(0xFFFFFFFFu, val, offset));
    }
    return val;
}

__device__ __forceinline__ void sync_mem() {
    asm volatile("" ::: "memory");
    __syncthreads();
    asm volatile("" ::: "memory");
}

__device__ __forceinline__ float block_reduce_sum(float val, float* s_red, int tid, int bdim) {
    val = warp_reduce_sum(val);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5;
    if (lane == 0) {
        s_red[warp] = val;
    }
    sync_mem();
    if (warp == 0) {
        float v = (lane < n_warps) ? s_red[lane] : 0.0f;
        v = warp_reduce_sum(v);
        if (lane == 0) s_red[32] = v;
    }
    sync_mem();
    const float res = *(volatile float*)&s_red[32];
    sync_mem();
    return res;
}

__device__ __forceinline__ float block_reduce_max(float val, float* s_red, int tid, int bdim) {
    val = warp_reduce_max(val);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5;
    if (lane == 0) {
        s_red[warp] = val;
    }
    sync_mem();
    if (warp == 0) {
        float v = (lane < n_warps) ? s_red[lane] : -3.402823466e+38f;
        v = warp_reduce_max(v);
        if (lane == 0) s_red[32] = v;
    }
    sync_mem();
    const float res = *(volatile float*)&s_red[32];
    sync_mem();
    return res;
}

// Batched 6-value block sum reduction (requires bdim <= 256 / n_warps <= 8): 2 __syncthreads() instead of 54!
__device__ __forceinline__ void block_reduce_sum6(
    float v0, float v1, float v2, float v3, float v4, float v5,
    float* s_red, int tid, int bdim,
    float* o0, float* o1, float* o2, float* o3, float* o4, float* o5
) {
    v0 = warp_reduce_sum(v0);
    v1 = warp_reduce_sum(v1);
    v2 = warp_reduce_sum(v2);
    v3 = warp_reduce_sum(v3);
    v4 = warp_reduce_sum(v4);
    v5 = warp_reduce_sum(v5);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5; // <= 8 for bdim <= 256
    if (lane == 0) {
        s_red[0 * 8 + warp] = v0;
        s_red[1 * 8 + warp] = v1;
        s_red[2 * 8 + warp] = v2;
        s_red[3 * 8 + warp] = v3;
        s_red[4 * 8 + warp] = v4;
        s_red[5 * 8 + warp] = v5;
    }
    sync_mem();
    if (tid < 6) {
        float s = 0.0f;
        for (int w = 0; w < n_warps; ++w) {
            s += s_red[tid * 8 + w];
        }
        s_red[64 + tid] = s;
    }
    sync_mem();
    *o0 = *(volatile float*)&s_red[64 + 0];
    *o1 = *(volatile float*)&s_red[64 + 1];
    *o2 = *(volatile float*)&s_red[64 + 2];
    *o3 = *(volatile float*)&s_red[64 + 3];
    *o4 = *(volatile float*)&s_red[64 + 4];
    *o5 = *(volatile float*)&s_red[64 + 5];
    sync_mem();
}

// Batched 2-sum + 1-max block reduction (requires bdim <= 256 / n_warps <= 8): 2 __syncthreads() instead of 6!
__device__ __forceinline__ void block_reduce_sum2_max1(
    float sum0, float sum1, float max0,
    float* s_red, int tid, int bdim,
    float* o_sum0, float* o_sum1, float* o_max0
) {
    sum0 = warp_reduce_sum(sum0);
    sum1 = warp_reduce_sum(sum1);
    max0 = warp_reduce_max(max0);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5; // <= 8 for bdim <= 256
    if (lane == 0) {
        s_red[0 * 8 + warp] = sum0;
        s_red[1 * 8 + warp] = sum1;
        s_red[2 * 8 + warp] = max0;
    }
    sync_mem();
    if (tid < 3) {
        if (tid < 2) {
            float s = 0.0f;
            for (int w = 0; w < n_warps; ++w) {
                s += s_red[tid * 8 + w];
            }
            s_red[64 + tid] = s;
        } else {
            float mx = -3.402823466e+38f;
            for (int w = 0; w < n_warps; ++w) {
                mx = fmaxf(mx, s_red[2 * 8 + w]);
            }
            s_red[64 + 2] = mx;
        }
    }
    sync_mem();
    *o_sum0 = *(volatile float*)&s_red[64 + 0];
    *o_sum1 = *(volatile float*)&s_red[64 + 1];
    *o_max0 = *(volatile float*)&s_red[64 + 2];
    sync_mem();
}

__device__ __forceinline__ void block_reduce_max2(
    float m0, float m1,
    float* s_red, int tid, int bdim,
    float* o_m0, float* o_m1
) {
    m0 = warp_reduce_max(m0);
    m1 = warp_reduce_max(m1);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5;
    if (lane == 0) {
        s_red[0 * 8 + warp] = m0;
        s_red[1 * 8 + warp] = m1;
    }
    sync_mem();
    if (tid < 2) {
        float mx = -3.402823466e+38f;
        for (int w = 0; w < n_warps; ++w) {
            mx = fmaxf(mx, s_red[tid * 8 + w]);
        }
        s_red[64 + tid] = mx;
    }
    sync_mem();
    *o_m0 = *(volatile float*)&s_red[64 + 0];
    *o_m1 = *(volatile float*)&s_red[64 + 1];
    sync_mem();
}

static_assert(
    RESID_FEAT_MAX_M_MAIN <= 4096 && RESID_FEAT_MAX_M_SHORT <= 4096,
    "d_fft_twiddle_4096 supports FFT sizes M <= 4096"
);

// In-place mixed Radix-4 / Radix-2 Cooley-Tukey FFT in shared memory using precomputed twiddle LUT.
// Zero __sincosf() SFU calls, half the stages and __syncthreads() for power-of-4 sizes (4096, 1024, 256).
// dir = +1 for forward (exp(-i*2*pi*k*n/M)), -1 for UNSCALED inverse (exp(+i*2*pi*k*n/M); caller folds 1/M).
__device__ void smem_fft_radix2(float2* __restrict__ buf, int M, int dir, int tid, int bdim) {
    if (M <= 1) return;
    const int log_m = __ffs(M) - 1;
    const int shift = 32 - log_m;
    for (int i = tid; i < M; i += bdim) {
        const int r = (int)(__brev((unsigned int)i) >> shift);
        if (i < r) {
            const float2 tmp = buf[i];
            buf[i] = buf[r];
            buf[r] = tmp;
        }
    }
    __syncthreads();

    int stage = 0;
    int half = 1;

    // If log_m is odd (e.g. 2048, 512), run 1 initial Radix-2 stage (trivial twiddle = 1+0i!)
    if ((log_m & 1) != 0) {
        const int half_m = M >> 1;
        for (int idx = tid; idx < half_m; idx += bdim) {
            const int i0 = idx << 1;
            const int i1 = i0 + 1;
            const float2 u = buf[i0];
            const float2 v = buf[i1];
            buf[i0] = c_add(u, v);
            buf[i1] = c_sub(u, v);
        }
        __syncthreads();
        stage = 1;
        half = 2;
    }

    // Remaining stages are an even count -> fuse pairs into Radix-4 stages!
    const int quarter_m = M >> 2;
    const float dir_f = (dir > 0) ? 1.0f : -1.0f;

    // Fast path for stage == 0 (half == 1): j is always 0 -> all twiddles are 1+0i (zero loads, zero muls!)
    if (half == 1 && half < M) {
        for (int idx = tid; idx < quarter_m; idx += bdim) {
            const int i0 = idx << 2;
            const float2 x0 = buf[i0];
            const float2 x1 = buf[i0 + 1];
            const float2 x2 = buf[i0 + 2];
            const float2 x3 = buf[i0 + 3];
            const float2 t0 = c_add(x0, x1);
            const float2 t1 = c_sub(x0, x1);
            const float2 t2 = c_add(x2, x3);
            const float2 t3 = c_sub(x2, x3);
            const float2 t3_rot = (dir > 0) ? c_make(t3.y, -t3.x) : c_make(-t3.y, t3.x);
            buf[i0]     = c_add(t0, t2);
            buf[i0 + 2] = c_sub(t0, t2);
            buf[i0 + 1] = c_add(t1, t3_rot);
            buf[i0 + 3] = c_sub(t1, t3_rot);
        }
        __syncthreads();
        half = 4;
        stage = 2;
    }

    for (; half < M; half <<= 2, stage += 2) {
        const int step = half << 2;   // 4 * half
        const int mask = half - 1;
        // Twiddle step in 4096-point table for W_{4*half}^j = W_4096^(j * (4096 / (4*half)))
        const int tw_stride = 1024 >> stage; // = 4096 / (4 * half)
        for (int idx = tid; idx < quarter_m; idx += bdim) {
            const int grp = idx >> stage;
            const int j = idx & mask;
            const int i0 = grp * step + j;
            const int i1 = i0 + half;
            const int i2 = i1 + half;
            const int i3 = i2 + half;

            float2 x0 = buf[i0];
            float2 x1 = buf[i1];
            float2 x2 = buf[i2];
            float2 x3 = buf[i3];

            if (j != 0) {
                const int k1 = j * tw_stride;
                const int k2 = k1 << 1;
                const int k3 = k1 + k2;
                const float2 w1_raw = __ldg(&d_fft_twiddle_4096[k1]);
                const float2 w2_raw = __ldg(&d_fft_twiddle_4096[k2]);
                float2 w3_raw;
                if (k3 < 2048) {
                    w3_raw = __ldg(&d_fft_twiddle_4096[k3]);
                } else {
                    const float2 t = __ldg(&d_fft_twiddle_4096[k3 - 2048]);
                    w3_raw = c_make(-t.x, -t.y);
                }
                const float2 w1 = c_make(w1_raw.x, w1_raw.y * dir_f);
                const float2 w2 = c_make(w2_raw.x, w2_raw.y * dir_f);
                const float2 w3 = c_make(w3_raw.x, w3_raw.y * dir_f);
                x1 = c_mul(x1, w2);
                x2 = c_mul(x2, w1);
                x3 = c_mul(x3, w3);
            }

            const float2 t0 = c_add(x0, x1);
            const float2 t1 = c_sub(x0, x1);
            const float2 t2 = c_add(x2, x3);
            const float2 t3 = c_sub(x2, x3);
            const float2 t3_rot = (dir > 0) ? c_make(t3.y, -t3.x) : c_make(-t3.y, t3.x);

            buf[i0] = c_add(t0, t2);
            buf[i2] = c_sub(t0, t2);
            buf[i1] = c_add(t1, t3_rot);
            buf[i3] = c_sub(t1, t3_rot);
        }
        __syncthreads();
    }
}

// Exact port of percentile_active in loss.rs:293-306 (called by thread 0 on small arrays <= 256)
__device__ float dev_percentile_active(
    const float* __restrict__ vals,
    int n,
    int pct_num,
    int pct_den,
    float min_frac_of_max,
    float* __restrict__ tmp
) {
    float max_v = 0.0f;
    for (int i = 0; i < n; ++i) {
        if (vals[i] > max_v) max_v = vals[i];
    }
    if (max_v <= 0.0f) return 0.0f;
    const float thresh = max_v * min_frac_of_max;
    int m = 0;
    for (int i = 0; i < n; ++i) {
        if (vals[i] >= thresh) {
            tmp[m++] = vals[i];
        }
    }
    if (m < 2) return max_v;
    // Insertion sort on <= 256 elements
    for (int i = 1; i < m; ++i) {
        float key = tmp[i];
        int j = i - 1;
        while (j >= 0 && tmp[j] > key) {
            tmp[j + 1] = tmp[j];
            --j;
        }
        tmp[j + 1] = key;
    }
    const int idx = ((m - 1) * pct_num) / pct_den;
    return tmp[idx];
}

// Direct DFT band measurement for measure_vib_bands (loss.rs:866-909), length <= 256
__device__ void dev_measure_vib_bands(
    const float* cents_sl,
    int len,
    float* s_vwork,   // >= 256 floats
    float* s_vp2,     // >= 129 floats
    float* s_red,     // 256 floats
    int tid,
    int bdim,
    float* out_slow,
    float* out_fast,
    float* out_rate
) {
    if (len < 6) {
        *out_slow = 0.0f;
        *out_fast = 0.0f;
        *out_rate = 0.0f;
        return;
    }
    if (tid == 0) {
        float sum_c = 0.0f;
        for (int i = 0; i < len; ++i) sum_c += cents_sl[i];
        const float mean_c = sum_c / (float)len;
        const float denom = (float)(len - 1);
        for (int i = 0; i < len; ++i) {
            const float w = 0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / denom);
            s_vwork[i] = (cents_sl[i] - mean_c) * w;
        }
    }
    sync_mem();

    const int n_bins = len / 2 + 1;
    if (tid < n_bins) {
        const float angle_base = -2.0f * 3.14159265358979323846f * (float)tid / (float)len;
        float re = 0.0f, im = 0.0f;
        for (int i = 0; i < len; ++i) {
            float s, c;
            __sincosf(angle_base * (float)i, &s, &c);
            const float x = s_vwork[i];
            re += x * c;
            im += x * s;
        }
        s_vp2[tid] = re * re + im * im;
    }
    sync_mem();

    if (tid == 0) {
        const float c_df = (float)RESID_PAL_FPS / (float)len;
        float sum_slow2 = 0.0f, sum_fast2 = 0.0f, weighted_f = 0.0f, sum_all2 = 0.0f;
        for (int b = 0; b < n_bins; ++b) {
            const float cf = (float)b * c_df;
            const float p2 = s_vp2[b];
            if (cf >= 1.8f && cf <= 9.0f) {
                sum_slow2 += p2;
                weighted_f += cf * p2;
                sum_all2 += p2;
            } else if (cf > 9.0f && cf <= 24.0f) {
                sum_fast2 += p2;
                weighted_f += cf * p2;
                sum_all2 += p2;
            }
        }
        const float norm_d = fmaxf((float)len * 0.612f, 1.0f);
        const float slow_c = fminf(sqrtf(sum_slow2 * 2.0f) / norm_d, 240.0f);
        const float fast_c = fminf(sqrtf(sum_fast2 * 2.0f) / norm_d, 240.0f);
        const float tot_c = fminf(sqrtf(sum_all2 * 2.0f) / norm_d, 240.0f);
        const float rate = (tot_c >= 4.0f && sum_all2 > 1e-12f) ? (weighted_f / sum_all2) : 0.0f;
        s_red[0] = slow_c;
        s_red[1] = fast_c;
        s_red[2] = rate;
    }
    sync_mem();
    *out_slow = *(volatile float*)&s_red[0];
    *out_fast = *(volatile float*)&s_red[1];
    *out_rate = *(volatile float*)&s_red[2];
    sync_mem();
}

__device__ float dev_compute_acf_window(
    const float* __restrict__ wav,
    int wav_len,
    int w0,
    int w1,
    uint32_t sr,
    float f0,
    float* s_x,   // >= 6144 floats (in s_fft)
    float* s_red, // >= 64 floats
    int tid,
    int bdim
) {
    int end = (w1 < wav_len) ? w1 : wav_len;
    if (f0 < 40.0f || end <= w0 + 64) return 0.0f;
    int wlen = end - w0;
    if (wlen > 6144) wlen = 6144;
    if (wlen < 64) return 0.0f;

    float l_sum = 0.0f;
    for (int i = tid; i < wlen; i += bdim) {
        l_sum += __ldg(&wav[w0 + i]);
    }
    const float sum_x = block_reduce_sum(l_sum, s_red, tid, bdim);
    const float mean_x = sum_x / (float)wlen;

    float l_x2 = 0.0f;
    for (int i = tid; i < wlen; i += bdim) {
        const float d = __ldg(&wav[w0 + i]) - mean_x;
        s_x[i] = d;
        l_x2 += d * d;
    }
    const float tot_x2 = block_reduce_sum(l_x2, s_red, tid, bdim);
    if (tot_x2 <= 1e-6f * (float)wlen) return 0.0f;

    const float t0 = (float)sr / f0;
    int l0 = (int)llroundf(t0 * 0.94f);
    if (l0 < 4) l0 = 4;
    int l1 = (int)llroundf(t0 * 1.06f);
    if (l1 <= l0 || l1 + 32 > wlen) return 0.0f;
    const int step = (l1 > l0 + 31) ? ((l1 - l0 + 30) / 31) : 1;
    const int n_lags = (l1 - l0) / step + 1;

    const int lag_idx = tid >> 3;
    const int sub = tid & 7;
    float num = 0.0f, d1 = 0.0f, d2 = 0.0f;
    if (lag_idx < n_lags) {
        const int lag = l0 + lag_idx * step;
        const int n_p = wlen - lag;
        for (int i = sub; i < n_p; i += 8) {
            const float a = s_x[i];
            const float b = s_x[i + lag];
            num += a * b;
            d1 += a * a;
            d2 += b * b;
        }
    }
    num += __shfl_xor_sync(0xFFFFFFFFu, num, 4);
    d1  += __shfl_xor_sync(0xFFFFFFFFu, d1, 4);
    d2  += __shfl_xor_sync(0xFFFFFFFFu, d2, 4);
    num += __shfl_xor_sync(0xFFFFFFFFu, num, 2);
    d1  += __shfl_xor_sync(0xFFFFFFFFu, d1, 2);
    d2  += __shfl_xor_sync(0xFFFFFFFFu, d2, 2);
    num += __shfl_xor_sync(0xFFFFFFFFu, num, 1);
    d1  += __shfl_xor_sync(0xFFFFFFFFu, d1, 1);
    d2  += __shfl_xor_sync(0xFFFFFFFFu, d2, 1);
    if (lag_idx < n_lags && sub == 0) {
        s_red[lag_idx] = num / fmaxf(sqrtf(d1 * d2), 1e-12f);
    }
    __syncthreads();

    if (tid == 0) {
        float best_acf = 0.0f;
        for (int li = 0; li < n_lags; ++li) {
            if (s_red[li] > best_acf) best_acf = s_red[li];
        }
        if (best_acf > 1.0f) best_acf = 1.0f;
        s_red[32] = best_acf;
    }
    sync_mem();
    const float res = *(volatile float*)&s_red[32];
    sync_mem();
    return res;
}

__device__ float dev_compute_tick_spec_flux(
    const float* __restrict__ wav,
    int wav_len,
    uint32_t sr,
    int hop,
    int att_end,
    int gate_f,
    int last_aud_f,
    int n_frames,
    const float* s_norm_rms,
    float* g_t_win,
    float2* s_fft,
    float* s_prev,
    float* s_m0,
    float* s_m1,
    int* s_val_f,
    float* s_red,
    int32_t* s_i,
    int tid,
    int bdim
) {
    float tick_spec_flux = 0.0f;
    if (hop <= 2048 && last_aud_f > att_end + 1) {
        int t_fft = 1024;
        while (t_fft < hop * 2 && t_fft < 2048) t_fft <<= 1;
        const float inv_df_t = (float)t_fft / (float)sr;
        int t_k0 = (int)ceilf(50.0f * inv_df_t);
        if (t_k0 < 1) t_k0 = 1;
        const int max_half = (t_fft >> 1) - 1;
        if (t_k0 > max_half) t_k0 = max_half;
        int t_k1 = (int)floorf(6000.0f * inv_df_t);
        if (t_k1 < t_k0) t_k1 = t_k0;
        if (t_k1 > max_half) t_k1 = max_half;
        const int k_cnt = t_k1 - t_k0 + 1;

        if (k_cnt >= 2 && k_cnt <= 512) {
            const float w_den = (hop > 1) ? (float)(hop - 1) : 1.0f;
            for (int i = tid; i < hop; i += bdim) {
                g_t_win[i] = (hop > 1)
                    ? (0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / w_den))
                    : 1.0f;
            }
            if (tid == 0) {
                const int aud_end = (last_aud_f < n_frames) ? last_aud_f : n_frames;
                int nv = 0;
                for (int f = att_end; f < aud_end; ++f) {
                    if (f != gate_f && s_norm_rms[f] >= 0.12f && f * hop + hop <= wav_len) {
                        s_val_f[nv++] = f;
                    }
                }
                s_i[22] = nv;
            }
            sync_mem();

            const int n_val = *(volatile int32_t*)&s_i[22];
            if (n_val >= 2) {
                float sum_d = 0.0f;
                float sum_d2 = 0.0f;
                int cnt_p = 0;
                int prev_f = -10;
                bool prev_ok = false;

                for (int vi = 0; vi < n_val; vi += 2) {
                    const int f0_i = s_val_f[vi];
                    const bool has_f1 = (vi + 1 < n_val);
                    const int f1_i = has_f1 ? s_val_f[vi + 1] : 0;
                    const int base0 = f0_i * hop;
                    const int base1 = f1_i * hop;

                    for (int i = tid; i < t_fft; i += bdim) {
                        if (i < hop) {
                            const float w = g_t_win[i];
                            const float x0 = __ldg(&wav[base0 + i]) * w;
                            const float x1 = has_f1 ? (__ldg(&wav[base1 + i]) * w) : 0.0f;
                            s_fft[i] = c_make(x0, x1);
                        } else {
                            s_fft[i] = c_make(0.0f, 0.0f);
                        }
                    }
                    __syncthreads();

                    smem_fft_radix2(s_fft, t_fft, +1, tid, bdim);

                    float l_sq0 = 0.0f, l_sq1 = 0.0f;
                    for (int ki = tid; ki < k_cnt; ki += bdim) {
                        const int k = t_k0 + ki;
                        const float2 a = s_fft[k];
                        const float2 b = s_fft[t_fft - k];
                        const float x0_re = 0.5f * (a.x + b.x);
                        const float x0_im = 0.5f * (a.y - b.y);
                        const float m0 = sqrtf(x0_re * x0_re + x0_im * x0_im);
                        s_m0[ki] = m0;
                        l_sq0 += m0 * m0;
                        if (has_f1) {
                            const float x1_re = 0.5f * (a.y + b.y);
                            const float x1_im = 0.5f * (b.x - a.x);
                            const float m1 = sqrtf(x1_re * x1_re + x1_im * x1_im);
                            s_m1[ki] = m1;
                            l_sq1 += m1 * m1;
                        }
                    }
                    float sq0, sq1, dum_m;
                    block_reduce_sum2_max1(l_sq0, l_sq1, 0.0f, s_red, tid, bdim, &sq0, &sq1, &dum_m);

                    const float nrm0 = sqrtf(sq0);
                    const float nrm1 = sqrtf(sq1);
                    const bool ok0 = (nrm0 > 1e-7f);
                    const bool ok1 = (has_f1 && nrm1 > 1e-7f);
                    const float inv0 = ok0 ? (1.0f / nrm0) : 0.0f;
                    const float inv1 = ok1 ? (1.0f / nrm1) : 0.0f;

                    const bool pair_prev_0 = (vi > 0 && f0_i == prev_f + 1 && prev_ok && ok0);
                    const bool pair_0_1    = (has_f1 && f1_i == f0_i + 1 && ok0 && ok1);

                    float l_d2_prev0 = 0.0f, l_d2_01 = 0.0f;
                    for (int ki = tid; ki < k_cnt; ki += bdim) {
                        const float u0 = s_m0[ki] * inv0;
                        if (pair_prev_0) {
                            const float d = u0 - s_prev[ki];
                            l_d2_prev0 += d * d;
                        }
                        if (has_f1) {
                            const float u1 = s_m1[ki] * inv1;
                            if (pair_0_1) {
                                const float d = u1 - u0;
                                l_d2_01 += d * d;
                            }
                            s_prev[ki] = u1;
                        } else {
                            s_prev[ki] = u0;
                        }
                    }
                    if (pair_prev_0 || pair_0_1) {
                        float d2_p0, d2_01;
                        block_reduce_sum2_max1(l_d2_prev0, l_d2_01, 0.0f, s_red, tid, bdim, &d2_p0, &d2_01, &dum_m);
                        if (pair_prev_0) {
                            sum_d += sqrtf(d2_p0);
                            sum_d2 += d2_p0;
                            ++cnt_p;
                        }
                        if (pair_0_1) {
                            sum_d += sqrtf(d2_01);
                            sum_d2 += d2_01;
                            ++cnt_p;
                        }
                    } else {
                        __syncthreads();
                    }
                    prev_f = has_f1 ? f1_i : f0_i;
                    prev_ok = has_f1 ? ok1 : ok0;
                }
                if (cnt_p > 0) {
                    const float c_f = (float)cnt_p;
                    tick_spec_flux = 0.4f * (sum_d / c_f) + 0.6f * sqrtf(sum_d2 / c_f);
                }
            }
        }
    }
    return tick_spec_flux;
}

// ============================================================================
// Stage 2b: Full-GPU AudioFeatures Extraction Kernel
// Launch: gridDim.x = batch_size, blockDim.x = 256 (1 thread-block per note)
// Operates directly on d_samples in VRAM -> zero D2H waveform copy!
// ============================================================================

extern "C" __global__ __launch_bounds__(256, 2) void resid_fp_extract_features_batch(
    const float* __restrict__ samples_in,      // [batch_size * sample_note_stride]
    const float* __restrict__ env_peaks_in,    // [batch_size] or nullptr
    const float* __restrict__ note_gate_sec,   // [batch_size] (< 0 => None) or nullptr
    const FeatureMasksGpu* __restrict__ masks_arr,
    const int32_t* __restrict__ mask_indices,  // [batch_size] or nullptr (use 0)
    float* __restrict__ scratch_buf,           // [batch_size * RESID_FEAT_SCRATCH_FLOATS]
    GpuAudioFeatures* __restrict__ out_feats,  // [batch_size]
    int32_t batch_size,
    int32_t n_out_samples,
    int32_t sample_note_stride,
    float env_peak_scalar,
    const uint32_t* __restrict__ patch_flags,  // [batch_size] or nullptr (default IS_REF)
    const float* __restrict__ raw_peaks_in     // [batch_size] pre-norm peak or nullptr
) {
    const int note_idx = (int)blockIdx.x;
    if (note_idx >= batch_size) return;

    const int tid = (int)threadIdx.x;
    const int bdim = (int)blockDim.x; // 256

    const uint32_t pflags = (patch_flags != nullptr) ? patch_flags[note_idx] : RESID_PATCH_FLAG_IS_REF;
    const bool flag_is_ref = (pflags & RESID_PATCH_FLAG_IS_REF) != 0u;
    const bool flag_fast_f1 = (pflags & RESID_PATCH_FLAG_FAST_F1) != 0u;
    const bool flag_pitch_static = ((pflags & RESID_PATCH_FLAG_PITCH_STATIC) != 0u) || flag_fast_f1;
    const bool flag_skip_tick_flux = ((pflags & RESID_PATCH_FLAG_SKIP_TICK_FLUX) != 0u) || flag_fast_f1;

    const int mask_idx = (mask_indices != nullptr) ? mask_indices[note_idx] : 0;
    const FeatureMasksGpu* __restrict__ m = &masks_arr[mask_idx];

    const float* __restrict__ wav = samples_in + (size_t)note_idx * (size_t)sample_note_stride;
    const int wav_len = n_out_samples;
    const uint32_t sr = m->sr;
    const int hop = m->hop;
    const int win_len = m->win_len;
    const int n_bins = m->n_bins;
    const int m_main = m->m_main;

    int n_frames = (wav_len >= win_len) ? ((wav_len - win_len) / hop + 1) : 1;
    if (n_frames > RESID_FEAT_MAX_FRAMES) n_frames = RESID_FEAT_MAX_FRAMES;

    // Shared memory layout (~32.0 KB total -> fits 3 blocks/SM in 100 KB SMEM carveout on SM 8.9!)
    __shared__ union {
        struct {
            float2 fft[RESID_FEAT_MAX_M_MAIN];        // 2048 * 2 = 4096 floats
            float  pow_dual[RESID_FEAT_MAX_BINS * 2]; // 1025 * 2 = 2050 floats
        } stft;
        struct {
            float erms[1024];
            float fwork[1024];
        } stage_c;
        struct {
            float env20[512];
            float d2_env[512];
            float d2_pk[512];
            float tmp[512];
        } stage_e;
        struct {
            float vbuf[RESID_FEAT_MAX_V_WIN];
            float vmag[512];
            float f_inst[256];
            int   f_idxs[256];
            float cents[256];
            float vwork[256];
            float vp2[256];
        } stage_f;
        float acf_x[6144];
        struct {
            float2 fft[RESID_FEAT_MAX_M_MAIN];
            float  prev[512];
            float  m0[512];
            float  m1[512];
            int    val_f[256];
        } stage_h;
    } s_u;
    __shared__ float s_red[256];                    // 1,024 B
    __shared__ float s_rms_env[RESID_FEAT_MAX_FRAMES];      // 1,024 B
    __shared__ float s_norm_rms[RESID_FEAT_MAX_FRAMES];     // 1,024 B
    __shared__ float s_dc_ratio[RESID_FEAT_MAX_FRAMES];     // 1,024 B
    __shared__ float s_centroid_oct[RESID_FEAT_MAX_FRAMES]; // 1,024 B
    __shared__ float s_sub_ratio[RESID_FEAT_MAX_FRAMES];    // 1,024 B
    __shared__ float s_inter_ratio[RESID_FEAT_MAX_FRAMES];  // 1,024 B
    __shared__ int32_t s_i[32];                             // 128 B
    __shared__ float s_f[32];                               // 128 B

    // Global scratch slices for this note (16,384 floats total)
    float* sc = scratch_buf + (size_t)note_idx * (size_t)RESID_FEAT_SCRATCH_FLOATS;
    float* g_norm_harm = sc;                  // [256 * 16] = 4,096
    float* g_norm_erb  = sc + 4096;           // [256 * 24] = 6,144
    float* g_mean_pow  = sc + 10240;          // [1,028]
    float* g_rs_bpow   = sc + 11268;          // [96 * 9] = 864
    float* g_s_fmax    = sc + 12132;          // [96]
    float* g_s_shape   = sc + 12228;          // [96 * 9] = 864

    GpuAudioFeatures* __restrict__ dst = &out_feats[note_idx];

    // Zero g_mean_pow
    for (int b = tid; b < n_bins; b += bdim) {
        g_mean_pow[b] = 0.0f;
    }

    // ------------------------------------------------------------------------
    // Stage A: raw_rms, raw_peak, rms_env[0..n_frames], gate_f, rise_frame
    // ------------------------------------------------------------------------
    float local_sq = 0.0f;
    float local_pk = 0.0f;
    for (int i = tid; i < wav_len; i += bdim) {
        const float v = __ldg(&wav[i]);
        local_sq += v * v;
        const float av = fabsf(v);
        if (av > local_pk) local_pk = av;
    }
    const float total_sq = block_reduce_sum(local_sq, s_red, tid, bdim);
    const float raw_peak = block_reduce_max(local_pk, s_red, tid, bdim);
    if (tid == 0) {
        s_f[0] = (wav_len > 0) ? sqrtf(total_sq / (float)wav_len) : 0.0f;
        float eff_raw_peak = raw_peak;
        if (raw_peaks_in != nullptr) {
            const float rp = raw_peaks_in[note_idx];
            if (rp > eff_raw_peak) eff_raw_peak = rp;
        }
        s_f[1] = eff_raw_peak;
        s_f[2] = (env_peaks_in != nullptr) ? env_peaks_in[note_idx] : env_peak_scalar;
    }
    __syncthreads();

    // 1 warp per frame: coalesced loads + warp-shuffle reduction, 1 __syncthreads() total!
    // Store per-frame pre-DC-blocker time-domain DC offset ratio |mean|/rms in the unused upper half of s_u.stft.fft (0 extra SMEM).
    float* s_dc_off_tmp = ((float*)s_u.stft.fft) + RESID_FEAT_MAX_FRAMES;
    {
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        const float inv_win_len = 1.0f / (float)win_len;
        for (int f = warp; f < n_frames; f += n_warps) {
            const int s0 = f * hop;
            float f_sq = 0.0f;
            float f_sum_v = 0.0f;
            for (int i = lane; i < win_len; i += 32) {
                const int idx = s0 + i;
                const float v = (idx < wav_len) ? __ldg(&wav[idx]) : 0.0f;
                f_sq += v * v;
                f_sum_v += v;
            }
            const float sum_sq = warp_reduce_sum(f_sq);
            const float sum_v = warp_reduce_sum(f_sum_v);
            if (lane == 0) {
                const float rms_f = sqrtf(sum_sq * inv_win_len + 1e-8f);
                s_rms_env[f] = rms_f;
                s_dc_off_tmp[f] = fminf(1.0f, fabsf(sum_v * inv_win_len) / rms_f);
            }
        }
        __syncthreads();
    }

    if (tid == 0) {
        float max_rms = 0.0f;
        for (int f = 0; f < n_frames; ++f) {
            if (s_rms_env[f] > max_rms) max_rms = s_rms_env[f];
        }
        float* sort_tmp = (float*)s_u.stft.fft;
        float p95 = dev_percentile_active(s_rms_env, n_frames, 95, 100, 0.05f, sort_tmp);
        p95 = fmaxf(fmaxf(p95, max_rms * 0.25f), 1e-6f);
        float max_dc_offset = 0.0f;
        const float inv_p95 = 1.0f / (p95 + 1e-6f);
        for (int f = 0; f < n_frames; ++f) {
            const float nr = s_rms_env[f] * inv_p95;
            s_norm_rms[f] = nr;
            dst->rms[f] = nr;
            if (nr >= 0.05f && s_dc_off_tmp[f] > max_dc_offset) {
                max_dc_offset = s_dc_off_tmp[f];
            }
        }
        dst->max_dc_offset = max_dc_offset;

        const float gs = (note_gate_sec != nullptr) ? note_gate_sec[note_idx] : -1.0f;
        int gate_f = (gs >= 0.0f)
            ? (int)llroundf(gs * (float)RESID_PAL_FPS)
            : ((n_frames > 12) ? (n_frames - 12) : 4);
        if (n_frames > 4) {
            if (gate_f < 2) gate_f = 2;
            if (gate_f > n_frames - 2) gate_f = n_frames - 2;
        } else {
            if (gate_f < 1) gate_f = 1;
            if (gate_f > n_frames) gate_f = n_frames;
        }

        int rise_frame = -1;
        for (int f = 0; f < gate_f; ++f) {
            if (s_norm_rms[f] >= 0.80f) { rise_frame = f; break; }
        }
        if (rise_frame < 0) {
            for (int f = 0; f < n_frames; ++f) {
                if (s_norm_rms[f] >= 0.80f) { rise_frame = f; break; }
            }
        }
        if (rise_frame < 0) rise_frame = 1;

        int att_end = rise_frame + 1;
        if (att_end < 3) att_end = 3;
        if (att_end > gate_f) att_end = gate_f;
        if (att_end < 1) att_end = 1;

        int early_end = att_end + 6;
        if (early_end > gate_f) early_end = gate_f;
        if (early_end < att_end) early_end = att_end;

        int sust_start = 0;
        if (gate_f > 1) {
            sust_start = (early_end > 2) ? early_end : 2;
            if (sust_start > gate_f - 1) sust_start = gate_f - 1;
        }
        int sust_diff = (gate_f > sust_start) ? ((gate_f - sust_start) / 2) : 0;
        if (sust_diff < 1) sust_diff = 1;
        int sust_mid = sust_start + sust_diff;
        if (sust_mid > gate_f) sust_mid = gate_f;

        int rel_mid = (gate_f + 9 < n_frames) ? (gate_f + 9) : n_frames;
        int rel_end = (gate_f + 12 < n_frames) ? (gate_f + 12) : n_frames;

        int att_slice_len = att_end + 4;
        if (att_slice_len < 8) att_slice_len = 8;
        if (att_slice_len > n_frames) att_slice_len = n_frames;
        if (att_slice_len > RESID_FEAT_MAX_ATT_SLICE) att_slice_len = RESID_FEAT_MAX_ATT_SLICE;

        int last_aud_f = 0;
        for (int f = n_frames - 1; f >= 0; --f) {
            if (s_norm_rms[f] >= 0.04f) {
                last_aud_f = f + 1;
                break;
            }
        }

        const float gs_val = (gs >= 0.0f) ? gs : 0.220f;
        const float gate_s = (gs >= 0.0f) ? gs : ((float)gate_f * (1.0f / (float)RESID_PAL_FPS));
        int spec_f1 = n_frames;

        int pitch_s0_init = (int)llroundf(0.06f * (float)RESID_PAL_FPS);
        if (pitch_s0_init < 2) pitch_s0_init = 2;
        const int nf_m1_init = (n_frames > 0) ? (n_frames - 1) : 0;
        if (pitch_s0_init > nf_m1_init) pitch_s0_init = nf_m1_init;

        s_i[0] = gate_f;
        s_i[1] = rise_frame;
        s_i[2] = att_end;
        s_i[3] = early_end;
        s_i[4] = sust_start;
        s_i[5] = sust_mid;
        s_i[6] = rel_mid;
        s_i[7] = rel_end;
        s_i[8] = att_slice_len;
        s_i[9] = spec_f1;
        s_i[10] = 0; // active_sust_cnt for chroma
        s_i[11] = 0; // active_early_cnt for flatness/crest
        s_i[12] = 0; // active_sust_cnt for flatness/crest
        int b_act_end = m->flat_b0;
        int b_min_hi = 0x7FFFFFFF;
        for (int b = m->flat_b0; b < m->flat_b1; ++b) {
            const float fr = m->freqs[b];
            if (fr <= 9500.0f) {
                b_act_end = b + 1;
                if (b_min_hi == 0x7FFFFFFF && fr >= 1200.0f) b_min_hi = b;
            }
        }
        if (b_act_end > m->flat_b0 + 1 && (b_min_hi == 0x7FFFFFFF || b_min_hi >= b_act_end)) {
            b_min_hi = b_act_end - 1;
        }

        s_i[13] = pitch_s0_init;
        s_i[14] = last_aud_f;
        s_i[15] = 0; // active_early_bf_cnt
        s_i[16] = 0; // active_sust_bf_cnt
        s_i[17] = b_act_end;
        s_i[18] = b_min_hi;
        s_i[19] = 0; // inter_peak_aud_cnt
        s_i[20] = 0; // inter_peak_sust_cnt
        s_f[3] = max_rms;
        s_f[4] = gs_val;
        s_f[5] = (float)gate_s;
        s_f[10] = 0.0f;
        s_f[11] = 0.0f;
        s_f[12] = 0.0f;
        s_f[13] = 0.0f;
        for (int k = 0; k < 5; ++k) s_f[14 + k] = 0.0f;
        s_f[19] = 0.0f; // early_pitch top1_dev
        s_f[20] = 0.0f; // early_pitch top2_dev
        s_f[21] = 0.0f; // early_bf_sum
        s_f[22] = 0.0f; // sust_bf_sum
        s_f[23] = 0.0f; // inter_peak_aud_sum
        s_f[24] = 0.0f; // inter_peak_sust_sum
    }
    __syncthreads();

    const int gate_f = s_i[0];
    const int att_end = s_i[2];
    const int early_end = s_i[3];
    const int sust_start = s_i[4];
    const int sust_mid = s_i[5];
    const int rel_mid = s_i[6];
    const int rel_end = s_i[7];
    const int att_slice_len = s_i[8];
    const int spec_f1 = s_i[9];
    const int last_aud_f = s_i[14];
    const int sust_s0 = (gate_f > sust_start) ? sust_start : 0;
    const int sust_s1 = gate_f;

    // ------------------------------------------------------------------------
    // Stage B: Main STFT via Zero-Padded Pow2 Radix-4 FFT (2 real frames packed)
    // ------------------------------------------------------------------------
    const float f0_f32 = m->f0;
    const float f0_floor = f0_f32 * 0.8f;
    const float dc_max_hz = m->dc_max_hz;
    const bool has_sub = (m->has_sub != 0);
    const bool has_inter = (m->has_inter != 0);

    for (int f_pair = 0; f_pair < n_frames; f_pair += 2) {
        const int f0_idx = f_pair;
        const int f1_idx = f_pair + 1;
        const bool has_f1 = (f1_idx < n_frames);
        const int s0_0 = f0_idx * hop;
        const int s0_1 = f1_idx * hop;

        for (int i = tid; i < m_main; i += bdim) {
            if (i < win_len) {
                const float w = __ldg(&m->window[i]);
                const float x0 = ((s0_0 + i < wav_len) ? __ldg(&wav[s0_0 + i]) : 0.0f) * w;
                const float x1 = (has_f1 && (s0_1 + i < wav_len)) ? (__ldg(&wav[s0_1 + i]) * w) : 0.0f;
                s_u.stft.fft[i] = c_make(x0, x1);
            } else {
                s_u.stft.fft[i] = c_make(0.0f, 0.0f);
            }
        }
        __syncthreads();

        smem_fft_radix2(s_u.stft.fft, m_main, +1, tid, bdim);

        float* pow0 = s_u.stft.pow_dual;
        float* pow1 = s_u.stft.pow_dual + n_bins;
        for (int k = tid; k < n_bins; k += bdim) {
            if (k == 0) {
                const float2 z0 = s_u.stft.fft[0];
                pow0[0] = z0.x * z0.x;
                pow1[0] = z0.y * z0.y;
            } else {
                const float2 a = s_u.stft.fft[k];
                const float2 b = s_u.stft.fft[m_main - k];
                const float x0_re = 0.5f * (a.x + b.x);
                const float x0_im = 0.5f * (a.y - b.y);
                const float x1_re = 0.5f * (a.y + b.y);
                const float x1_im = 0.5f * (b.x - a.x);
                pow0[k] = x0_re * x0_re + x0_im * x0_im;
                pow1[k] = x1_re * x1_re + x1_im * x1_im;
            }
        }
        __syncthreads();

        // Reduce both frames f0_idx and (if valid) f1_idx
        for (int half_f = 0; half_f < (has_f1 ? 2 : 1); ++half_f) {
            const int f = f_pair + half_f;
            const float* __restrict__ p_row = (half_f == 0) ? pow0 : pow1;

            // 1 & 2. Harmonics H1..H16 (Warp 0, lanes 0..15) AND 24-Band ERB (Warp 1, lanes 0..23)
            // Execute simultaneously on disjoint warps using warp shuffles -> ZERO __syncthreads()!
            if (tid < 32) {
                float h_val = 0.0f;
                if (tid < 16) {
                    const int b0 = m->harm_b0[tid];
                    const int b1 = m->harm_b1[tid];
                    if (b0 >= 0) {
                        float mx = 0.0f;
                        for (int b = b0; b <= b1; ++b) {
                            const float mag = sqrtf(p_row[b]);
                            if (mag > mx) mx = mag;
                        }
                        h_val = mx;
                    }
                }
                float sq_sum = h_val * h_val;
                #pragma unroll
                for (int off = 8; off > 0; off >>= 1) {
                    sq_sum += __shfl_xor_sync(0xFFFFFFFFu, sq_sum, off);
                }
                if (tid < 16) {
                    const float h_ref = fmaxf(sqrtf(sq_sum), 1e-4f);
                    g_norm_harm[f * 16 + tid] = log1pf((h_val / h_ref) * 6.0f) * m->harm_weights[tid];
                    if (tid < 5 && f >= s_i[13] && s_norm_rms[f] >= 0.04f) {
                        s_f[14 + tid] += h_val;
                    }
                }
            } else if (tid < 64) {
                const int bi = tid - 32;
                float erb_s = 0.0f;
                if (bi < 24) {
                    const int b0 = m->erb_b0[bi];
                    const int b1 = m->erb_b1[bi];
                    for (int b = b0; b < b1; ++b) {
                        erb_s += p_row[b];
                    }
                }
                float max_p = fmaxf(erb_s, 1e-8f);
                #pragma unroll
                for (int off = 16; off > 0; off >>= 1) {
                    max_p = fmaxf(max_p, __shfl_xor_sync(0xFFFFFFFFu, max_p, off));
                }
                if (bi < 24) {
                    const float ratio = fmaxf(erb_s / max_p, 1e-6f);
                    float db = 10.0f * log10f(ratio);
                    if (db < -60.0f) db = -60.0f;
                    if (db > 0.0f) db = 0.0f;
                    g_norm_erb[f * 24 + bi] = db * (1.0f / 60.0f) + 1.0f;
                }
            }

            // 3. Sub-rumble, interharmonic, DC ratio, spectral centroid, sustain mean_pow
            float l_tot = 0.0f, l_sub = 0.0f, l_int = 0.0f, l_dc = 0.0f;
            float l_fe = 0.0f, l_wf = 0.0f;
            float l_max_tot_p = 0.0f, l_max_int_p = 0.0f;
            const bool accum_sust = (f >= sust_s0 && f < sust_s1 && s_norm_rms[f] >= 0.05f);

            for (int b = tid; b < n_bins; b += bdim) {
                const float p = p_row[b];
                l_tot += p;
                if (p > l_max_tot_p) l_max_tot_p = p;
                if (has_sub && m->sub_mask[b] != 0u) l_sub += p;
                if (has_inter && m->interharm_mask[b] != 0u) {
                    l_int += p;
                    if (p > l_max_int_p) l_max_int_p = p;
                }
                const float fr = __ldg(&m->freqs[b]);
                if (fr <= dc_max_hz) l_dc += p;
                if (m->valid_f_mask[b] != 0u) {
                    const float mag = sqrtf(p);
                    l_fe += mag;
                    l_wf += mag * fr;
                }
                if (accum_sust) {
                    g_mean_pow[b] += p;
                }
            }
            float tot_p, sub_p, int_p, dc_p, fe_p, wf_p;
            block_reduce_sum6(
                l_tot, l_sub, l_int, l_dc, l_fe, l_wf,
                s_red, tid, bdim,
                &tot_p, &sub_p, &int_p, &dc_p, &fe_p, &wf_p
            );
            float max_tot_p = 0.0f, max_int_p = 0.0f;
            if (has_inter) {
                __syncthreads();
                block_reduce_max2(l_max_tot_p, l_max_int_p, s_red, tid, bdim, &max_tot_p, &max_int_p);
            }

            if (tid == 0) {
                const float inv_tot8 = 1.0f / (tot_p + 1e-8f);
                s_sub_ratio[f] = sub_p * inv_tot8;
                s_inter_ratio[f] = int_p * inv_tot8;
                s_dc_ratio[f] = dc_p / (tot_p + 1e-9f);
                const float chz = wf_p / (fe_p + 1e-7f);
                s_centroid_oct[f] = log2f(fmaxf(chz, f0_floor) / f0_f32);
                if (accum_sust) s_i[10] += 1;
                if (has_inter) {
                    const float pk_ratio = fmaxf(max_int_p / fmaxf(max_tot_p, 1e-12f), 1e-5f);
                    const float pk_db = fminf(fmaxf(10.0f * log10f(pk_ratio), -45.0f), 0.0f);
                    const float frame_ip = fminf(fmaxf((pk_db + 45.0f) * (1.0f / 45.0f), 0.0f), 1.0f);
                    const int aud_end_ip = (last_aud_f < n_frames) ? last_aud_f : n_frames;
                    if (f >= att_end && f < aud_end_ip && s_norm_rms[f] >= 0.04f) {
                        s_f[23] += frame_ip; s_i[19] += 1;
                    }
                    if (f >= sust_s0 && f < sust_s1) {
                        s_f[24] += frame_ip; s_i[20] += 1;
                    }
                }
            }
            __syncthreads();

            // 3b. 50..10500 Hz Spectral Flatness & Crest Factor (Early 0..min(gate_f, 7) and Sustain)
            const int early_flat_end = (gate_f < 7) ? gate_f : 7;
            const bool in_early_flat = (f < early_flat_end);
            const bool in_sust_flat = (f >= sust_s0 && f < sust_s1);
            const int flat_b0 = m->flat_b0;
            const int flat_b1 = m->flat_b1;
            const int n_flat = flat_b1 - flat_b0;
            if (n_flat >= 2 && (in_early_flat || in_sust_flat) && s_norm_rms[f] >= 0.05f) {
                float l_sum_m = 0.0f, l_sum_p = 0.0f, l_max_m = 0.0f;
                for (int b = flat_b0 + tid; b < flat_b1; b += bdim) {
                    const float p = p_row[b];
                    const float mag = sqrtf(p);
                    l_sum_m += mag;
                    l_sum_p += p;
                    if (mag > l_max_m) l_max_m = mag;
                }
                float sum_m, sum_p, max_m;
                block_reduce_sum2_max1(
                    l_sum_m, l_sum_p, l_max_m,
                    s_red, tid, bdim,
                    &sum_m, &sum_p, &max_m
                );
                const float inv_nf = 1.0f / (float)n_flat;
                const float mean_m = sum_m * inv_nf;
                const float rms_m = sqrtf(sum_p * inv_nf);
                if (mean_m > 1e-9f && rms_m > 1e-9f) {
                    const float m_floor = mean_m * 1e-4f;
                    float l_sum_log = 0.0f;
                    for (int b = flat_b0 + tid; b < flat_b1; b += bdim) {
                        const float mag = sqrtf(p_row[b]);
                        l_sum_log += logf(fmaxf(mag, m_floor));
                    }
                    const float sum_log = block_reduce_sum(l_sum_log, s_red, tid, bdim);
                    if (tid == 0) {
                        const float flat_f = fminf(fmaxf(expf(sum_log * inv_nf) / mean_m, 0.0f), 1.0f);
                        const float crest_raw = fmaxf(max_m / rms_m, 1.0f);
                        const float crest_f = fminf(fmaxf(logf(crest_raw) / (0.5f * logf((float)n_flat)), 0.0f), 1.0f);
                        if (in_early_flat) {
                            s_f[10] += flat_f;
                            s_f[11] += crest_f;
                            s_i[11] += 1;
                        }
                        if (in_sust_flat) {
                            s_f[12] += flat_f;
                            s_f[13] += crest_f;
                            s_i[12] += 1;
                        }
                    }
                    __syncthreads();
                }
            }

            // 3b-ter. Active-Span Spectral Flatness ([50 Hz .. max(1200 Hz, f_98%)] capped at 9500 Hz)
            {
                const int b_act_end = s_i[17];
                const int b_min_hi = s_i[18];
                const int aud_end_bf = (last_aud_f < n_frames) ? last_aud_f : n_frames;
                const bool in_early_bf = (f < early_flat_end) && (s_norm_rms[f] >= 0.05f);
                const bool in_sust_bf = (f >= sust_s0 && f < aud_end_bf) && (s_norm_rms[f] >= 0.04f);
                if (b_act_end > flat_b0 + 1 && (in_early_bf || in_sust_bf)) {
                    const int n_act = b_act_end - flat_b0;
                    const int warp = tid >> 5;
                    const int lane = tid & 31;
                    const int chunk = (n_act + 7) >> 3;
                    const int w_b0 = flat_b0 + warp * chunk;
                    int w_b1 = w_b0 + chunk;
                    if (w_b1 > b_act_end) w_b1 = b_act_end;
                    float w_p = 0.0f;
                    for (int b = w_b0 + lane; b < w_b1; b += 32) {
                        w_p += p_row[b];
                    }
                    w_p = warp_reduce_sum(w_p);
                    if (lane == 0) s_red[warp] = w_p;
                    __syncthreads();
                    if (tid == 0) {
                        float tot_p_act = 0.0f;
                        for (int w = 0; w < 8; ++w) tot_p_act += s_red[w];
                        int b_hi = -1;
                        if (tot_p_act > 1e-18f) {
                            const float target_p = 0.98f * tot_p_act;
                            float cum_p = 0.0f;
                            b_hi = b_act_end - 1;
                            for (int w = 0; w < 8; ++w) {
                                const float next_cum = cum_p + s_red[w];
                                const int cb0 = flat_b0 + w * chunk;
                                int cb1 = cb0 + chunk;
                                if (cb1 > b_act_end) cb1 = b_act_end;
                                if (next_cum >= target_p && cb1 - 1 >= b_min_hi) {
                                    float rc = cum_p;
                                    for (int b = cb0; b < cb1; ++b) {
                                        rc += p_row[b];
                                        if (rc >= target_p && b >= b_min_hi) { b_hi = b; break; }
                                    }
                                    break;
                                }
                                cum_p = next_cum;
                            }
                        }
                        *(int32_t*)&s_red[32] = b_hi;
                    }
                    __syncthreads();
                    const int b_hi = *(volatile int32_t*)&s_red[32];
                    __syncthreads();
                    if (b_hi >= flat_b0) {
                        const int cnt_act = b_hi - flat_b0 + 1;
                        const float inv_cnt = 1.0f / (float)cnt_act;
                        float l_sm = 0.0f;
                        for (int b = flat_b0 + tid; b <= b_hi; b += bdim) {
                            l_sm += sqrtf(p_row[b]);
                        }
                        const float sum_m = block_reduce_sum(l_sm, s_red, tid, bdim);
                        const float mean_m = sum_m * inv_cnt;
                        if (mean_m > 1e-9f) {
                            const float m_floor = mean_m * 1e-4f;
                            float l_sl = 0.0f;
                            for (int b = flat_b0 + tid; b <= b_hi; b += bdim) {
                                l_sl += logf(fmaxf(sqrtf(p_row[b]), m_floor));
                            }
                            const float sum_log = block_reduce_sum(l_sl, s_red, tid, bdim);
                            if (tid == 0) {
                                const float frame_bf = fminf(fmaxf(expf(sum_log * inv_cnt) / mean_m, 0.0f), 1.0f);
                                if (in_early_bf) { s_f[21] += frame_bf; s_i[15] += 1; }
                                if (in_sust_bf)  { s_f[22] += frame_bf; s_i[16] += 1; }
                            }
                            __syncthreads();
                        }
                    }
                }
            }

            // 3c. Time-Resolved Attack & Early-Sustain Pitch Deviation (1..early_pitch_end)
            int early_pitch_end = early_end + 4;
            if (early_pitch_end < 12) early_pitch_end = 12;
            if (early_pitch_end > gate_f) early_pitch_end = gate_f;
            if (early_pitch_end > n_frames) early_pitch_end = n_frames;
            if (!flag_pitch_static && f >= 1 && f < early_pitch_end && early_pitch_end > 2 && f0_f32 >= 40.0f
                && s_norm_rms[f] >= 0.08f && tot_p > 1e-10f) {
                const float df_hz = (float)sr / (float)m_main;
                const float inv_df_hz = 1.0f / df_hz;
                const float nyq_hz = (float)sr * 0.45f;
                if (tid < 73) {
                    const int q = -24 + tid;
                    const float st = (float)q * 0.5f;
                    const float fc = f0_f32 * exp2f(st * (1.0f / 12.0f));
                    float score = 0.0f;
                    if (fc >= 45.0f && fc * 2.0f < nyq_hz) {
                        auto comb_band_f = [&](float f_c) -> float {
                            if (f_c >= nyq_hz || f_c < 30.0f) return 0.0f;
                            const float bw = fmaxf(f_c * 0.035f, df_hz * 0.65f);
                            int b0 = (int)floorf((f_c - bw) * inv_df_hz);
                            if (b0 < 1) b0 = 1;
                            int b1 = (int)ceilf((f_c + bw) * inv_df_hz);
                            if (b1 > n_bins - 1) b1 = n_bins - 1;
                            float pk = 0.0f;
                            for (int b = b0; b <= b1; ++b) {
                                const float mp = p_row[b];
                                if (mp > pk) pk = mp;
                            }
                            return pk;
                        };
                        const float h1 = comb_band_f(fc);
                        const float h2 = comb_band_f(2.0f * fc);
                        const float h3 = comb_band_f(3.0f * fc);
                        const float h4 = comb_band_f(4.0f * fc);
                        const float base_w = (fabsf(st) <= 0.50f) ? 1.15f : 1.0f;
                        score = base_w * (h1 + 0.70f * h2 + 0.50f * h3 + 0.35f * h4) / tot_p;
                    }
                    s_red[tid] = score;
                    s_red[128 + tid] = st;
                }
                __syncthreads();
                if (tid == 0) {
                    float best_score = 0.0f, best_st = 0.0f;
                    for (int i = 0; i < 73; ++i) {
                        if (s_red[i] > best_score) {
                            best_score = s_red[i];
                            best_st = s_red[128 + i];
                        }
                    }
                    if (best_score >= 0.35f) {
                        const float d = fabsf(best_st);
                        if (d >= s_f[19]) {
                            s_f[20] = s_f[19];
                            s_f[19] = d;
                        } else if (d > s_f[20]) {
                            s_f[20] = d;
                        }
                    }
                }
                __syncthreads();
            }
        }
    }

    if (tid == 0) {
        dst->early_pitch_dev_st = s_f[20];
    }

    // Reduce harmonic summaries (threads 0..15)
    if (tid < 16) {
        auto mean_h = [&](int s, int e) -> float {
            if (e <= s) return 0.0f;
            float acc = 0.0f;
            for (int f = s; f < e; ++f) acc += g_norm_harm[f * 16 + tid];
            return acc / (float)(e - s);
        };
        const float ah = mean_h(0, att_end);
        const float eh = (early_end > att_end) ? mean_h(att_end, early_end) : ah;
        const float she = (sust_mid > sust_start) ? mean_h(sust_start, sust_mid) : mean_h(sust_s0, sust_s1);
        const float shl = (gate_f > sust_mid) ? mean_h(sust_mid, gate_f) : she;
        float flick = 0.0f;
        if (sust_s1 > sust_s0 + 1) {
            const float mh = mean_h(sust_s0, sust_s1);
            float var = 0.0f;
            for (int f = sust_s0; f < sust_s1; ++f) {
                const float d = g_norm_harm[f * 16 + tid] - mh;
                var += d * d;
            }
            flick = sqrtf(var / (float)(sust_s1 - sust_s0));
        }
        const float rh = (rel_end > gate_f) ? mean_h(gate_f, rel_end) : g_norm_harm[(n_frames - 1) * 16 + tid];
        dst->att_harm[tid] = ah;
        dst->early_harm[tid] = eh;
        dst->sust_harm_early[tid] = she;
        dst->sust_harm_late[tid] = shl;
        dst->sust_harm_flicker[tid] = flick;
        dst->rel_harm[tid] = rh;
    }

    // Reduce ERB summaries (threads 0..23) + copy att_erb_seq
    if (tid < 24) {
        auto mean_e = [&](int s, int e) -> float {
            if (e <= s) return 0.0f;
            float acc = 0.0f;
            for (int f = s; f < e; ++f) acc += g_norm_erb[f * 24 + tid];
            return acc / (float)(e - s);
        };
        const float ae = mean_e(0, att_end);
        const float see = (sust_mid > sust_start) ? mean_e(sust_start, sust_mid) : mean_e(sust_s0, sust_s1);
        const float sel = (gate_f > sust_mid) ? mean_e(sust_mid, gate_f) : see;
        const float se = mean_e(sust_s0, sust_s1);
        const float re = (rel_end > gate_f) ? mean_e(gate_f, rel_end) : sel;
        dst->att_erb[tid] = ae;
        dst->sust_erb_early[tid] = see;
        dst->sust_erb_late[tid] = sel;
        dst->sust_erb[tid] = se;
        dst->rel_erb[tid] = re;
        for (int f = 0; f < att_slice_len; ++f) {
            dst->att_erb_seq[f * 24 + tid] = g_norm_erb[f * 24 + tid];
        }
    }
    // 16x24 2D-ERB Grid across 0..grid_frames (coalesced across all 256 threads)
    {
        const int grid_frames = (rel_end < 1) ? 1 : ((rel_end > n_frames) ? n_frames : rel_end);
        for (int idx = tid; idx < 16 * 24; idx += bdim) {
            const int t = idx / 24;
            const int b = idx - t * 24;
            const int gf0 = (t * grid_frames) / 16;
            int gf1 = ((t + 1) * grid_frames) / 16;
            if (gf1 < gf0 + 1) gf1 = gf0 + 1;
            if (gf1 > grid_frames) gf1 = grid_frames;
            float acc = 0.0f;
            for (int f = gf0; f < gf1; ++f) {
                acc += g_norm_erb[f * 24 + b];
            }
            const int gspan = gf1 - gf0;
            dst->erb_grid_16x24[idx] = (gspan < 32) ? (acc * c_inv_u32[gspan]) : (acc / (float)gspan);
        }
    }
    __syncthreads();

    // Thread 0 computes ERB roughness, interior spec jumps, dc_thump, centroid, sub/inter, RMS segments
    if (tid == 0) {
        // Roughness (full audible span including release tail)
        const int r_end_raw = (last_aud_f > gate_f) ? last_aud_f : gate_f;
        const int r_end = (r_end_raw < n_frames) ? r_end_raw : n_frames;
        const int rough_s0 = (r_end >= 3) ? 1 : 0;
        const int r_s0 = (r_end > rough_s0 + 1) ? rough_s0 : 0;
        const int r_s1 = r_end;
        float spec_roughness = 0.0f;
        if (r_s1 > r_s0 + 2) {
            float sum_d = 0.0f, max_d = 0.0f;
            int cnt_d = 0;
            for (int f = r_s0; f < r_s1 - 1; ++f) {
                if (s_norm_rms[f] >= 0.03f && s_norm_rms[f + 1] >= 0.03f) {
                    float s = 0.0f;
                    for (int bi = 0; bi < 24; ++bi) {
                        const float d = g_norm_erb[(f + 1) * 24 + bi] - g_norm_erb[f * 24 + bi];
                        s += d * d * m->erb_error_weights[bi];
                    }
                    const float sd = sqrtf(s);
                    sum_d += sd;
                    if (sd > max_d) max_d = sd;
                    cnt_d++;
                }
            }
            if (cnt_d > 0) spec_roughness = (sum_d / (float)cnt_d) + 0.65f * max_d;
        }
        float amp_roughness = 0.0f;
        if (r_s1 > r_s0 + 2) {
            const int nd = r_s1 - 1 - r_s0;
            float mean_d = 0.0f;
            for (int f = r_s0; f < r_s1 - 1; ++f) mean_d += (s_norm_rms[f + 1] - s_norm_rms[f]);
            mean_d /= (float)nd;
            float var = 0.0f;
            for (int f = r_s0; f < r_s1 - 1; ++f) {
                const float d = (s_norm_rms[f + 1] - s_norm_rms[f]) - mean_d;
                var += d * d;
            }
            amp_roughness = sqrtf(var / (float)nd);
        }

        // Interior spectral jump, ERB bursts, upward mid/high ERB jump, DC thump
        const int spec_f0 = (gate_f > 0) ? 1 : 0;
        float max_spec_jump = 0.0f, max_hf_erb_burst = 0.0f, max_full_erb_burst = 0.0f, max_erb_notch = 0.0f;
        float max_up_erb_jump = 0.0f, max_dc_thump = 0.0f;
        if (spec_f1 > spec_f0 + 1) {
            for (int f = spec_f0 + 1; f < spec_f1; ++f) {
                if (s_norm_rms[f - 1] >= 0.05f && s_norm_rms[f] >= 0.05f) {
                    if (f != gate_f) {
                        float* diffs = (float*)s_u.stft.fft;
                        float l1 = 0.0f;
                        for (int b = 0; b < 24; ++b) {
                            const float d = fabsf(g_norm_erb[f * 24 + b] - g_norm_erb[(f - 1) * 24 + b]);
                            diffs[b] = d;
                            l1 += d;
                        }
                        for (int i = 1; i < 24; ++i) {
                            float k = diffs[i];
                            int j = i - 1;
                            while (j >= 0 && diffs[j] > k) { diffs[j + 1] = diffs[j]; --j; }
                            diffs[j + 1] = k;
                        }
                        float top6 = 0.0f;
                        for (int b = 18; b < 24; ++b) top6 += diffs[b];
                        const float sj = 0.4f * (l1 * (1.0f / 24.0f)) + 0.6f * (top6 * (1.0f / 6.0f));
                        if (sj > max_spec_jump) max_spec_jump = sj;
                    }

                    const bool has_f2 = (f >= spec_f0 + 2 && s_norm_rms[f - 2] >= 0.05f);
                    float* up_diffs = (float*)s_u.stft.fft;
                    float up_sum = 0.0f;
                    for (int bi = 0; bi < 18; ++bi) {
                        const int b = 6 + bi;
                        const float u1 = fmaxf(g_norm_erb[f * 24 + b] - g_norm_erb[(f - 1) * 24 + b], 0.0f);
                        const float u2 = has_f2
                            ? fmaxf(g_norm_erb[f * 24 + b] - g_norm_erb[(f - 2) * 24 + b], 0.0f)
                            : 0.0f;
                        const float u = fmaxf(u1, 0.85f * u2);
                        up_diffs[bi] = u;
                        up_sum += u;
                    }
                    for (int i = 1; i < 18; ++i) {
                        float k = up_diffs[i];
                        int j = i - 1;
                        while (j >= 0 && up_diffs[j] > k) { up_diffs[j + 1] = up_diffs[j]; --j; }
                        up_diffs[j + 1] = k;
                    }
                    float top6_up = 0.0f;
                    for (int bi = 12; bi < 18; ++bi) top6_up += up_diffs[bi];
                    const float uj = 0.4f * (up_sum * (1.0f / 18.0f)) + 0.6f * (top6_up * (1.0f / 6.0f));
                    if (uj > max_up_erb_jump) max_up_erb_jump = uj;

                    const float dc_j1 = fmaxf(s_dc_ratio[f] - s_dc_ratio[f - 1], 0.0f);
                    if (dc_j1 > max_dc_thump) max_dc_thump = dc_j1;

                    if (f + 1 < spec_f1 && s_norm_rms[f + 1] >= 0.05f) {
                        float hf_sp = 0.0f, full_sp = 0.0f, notch_sum = 0.0f;
                        for (int b = 0; b < 24; ++b) {
                            const float prev_b = g_norm_erb[(f - 1) * 24 + b];
                            const float next_b = g_norm_erb[(f + 1) * 24 + b];
                            const float cur_b = g_norm_erb[f * 24 + b];
                            const float nb = 0.5f * (prev_b + next_b);
                            const float diff = cur_b - nb;
                            full_sp += fabsf(diff) * m->erb_error_weights[b];
                            if (b >= 12 && diff > 0.0f) hf_sp += diff;
                            const float bridge = fminf(prev_b, next_b);
                            if (bridge > cur_b) notch_sum += (bridge - cur_b);
                        }
                        const float avg_hf = hf_sp * (1.0f / 12.0f);
                        const float avg_notch = notch_sum * (1.0f / 24.0f);
                        if (avg_hf > max_hf_erb_burst) max_hf_erb_burst = avg_hf;
                        if (full_sp > max_full_erb_burst) max_full_erb_burst = full_sp;
                        if (avg_notch > max_erb_notch) max_erb_notch = avg_notch;
                        const float dc_s2 = fmaxf(s_dc_ratio[f] - 0.5f * (s_dc_ratio[f - 1] + s_dc_ratio[f + 1]), 0.0f);
                        if (dc_s2 > max_dc_thump) max_dc_thump = dc_s2;
                    }
                }
            }
        }

        // Sub-rumble & interharm across audible post-attack frames (fallback to sustain)
        float sub_rumble = 0.0f, interharm_ratio = 0.0f;
        if (has_sub || has_inter) {
            float ss = 0.0f, si = 0.0f;
            int aud_cnt = 0;
            const int aud_end = (last_aud_f < n_frames) ? last_aud_f : n_frames;
            for (int f = att_end; f < aud_end; ++f) {
                if (s_norm_rms[f] >= 0.04f) {
                    ss += s_sub_ratio[f];
                    si += s_inter_ratio[f];
                    ++aud_cnt;
                }
            }
            if (aud_cnt == 0 && sust_s1 > sust_s0) {
                for (int f = sust_s0; f < sust_s1; ++f) {
                    ss += s_sub_ratio[f];
                    si += s_inter_ratio[f];
                    ++aud_cnt;
                }
            }
            if (aud_cnt > 0) {
                const float cnt = (float)aud_cnt;
                if (has_sub) sub_rumble = ss / cnt;
                if (has_inter) interharm_ratio = si / cnt;
            }
        }

        // Centroid trajectory
        float att_c = 0.0f;
        for (int f = 0; f < att_end; ++f) att_c += s_centroid_oct[f];
        att_c /= (float)att_end;
        float early_c = att_c;
        if (early_end > att_end) {
            float s = 0.0f;
            for (int f = att_end; f < early_end; ++f) s += s_centroid_oct[f];
            early_c = s / (float)(early_end - att_end);
        }
        float sust_c = early_c;
        if (gate_f > sust_start) {
            float num = 0.0f, den = 0.0f;
            for (int f = sust_start; f < gate_f; ++f) {
                if (s_norm_rms[f] >= 0.03f) {
                    const float w = fmaxf(s_norm_rms[f] * s_norm_rms[f], 1e-8f);
                    num += s_centroid_oct[f] * w;
                    den += w;
                }
            }
            if (den > 0.0f) sust_c = num / den;
        }

        // RMS stage averages & early decay curve
        float sust_early_rms = s_norm_rms[n_frames - 1];
        if (sust_mid > sust_start) {
            float s = 0.0f;
            for (int f = sust_start; f < sust_mid; ++f) s += s_norm_rms[f];
            sust_early_rms = s / (float)(sust_mid - sust_start);
        }
        float sust_late_rms = sust_early_rms;
        if (gate_f > sust_mid) {
            float s = 0.0f;
            for (int f = sust_mid; f < gate_f; ++f) s += s_norm_rms[f];
            sust_late_rms = s / (float)(gate_f - sust_mid);
        }
        float rel_rms = 0.0f;
        if (rel_mid > gate_f) {
            float s = 0.0f;
            for (int f = gate_f; f < rel_mid; ++f) s += s_norm_rms[f];
            rel_rms = s / (float)(rel_mid - gate_f);
        }
        float rel_late_rms = 0.0f;
        if (n_frames > rel_mid) {
            float s = 0.0f;
            for (int f = rel_mid; f < n_frames; ++f) s += s_norm_rms[f];
            rel_late_rms = s / (float)(n_frames - rel_mid);
        }

        int ed_len = (gate_f < 16) ? gate_f : 16;
        ed_len = (ed_len > 1) ? (ed_len - 1) : 0;
        if (ed_len > 15) ed_len = 15;
        for (int k = 0; k < ed_len; ++k) dst->early_decay_curve[k] = s_norm_rms[1 + k];

        dst->raw_rms = s_f[0];
        dst->raw_peak = s_f[1];
        dst->env_peak = s_f[2];
        dst->rise_frame = s_i[1];
        dst->att_slice_len = att_slice_len;
        dst->gate_frames = gate_f;
        dst->n_frames = n_frames;
        dst->early_decay_len = ed_len;
        dst->sust_early_rms = sust_early_rms;
        dst->sust_late_rms = sust_late_rms;
        dst->rel_rms = rel_rms;
        dst->rel_late_rms = rel_late_rms;
        dst->spec_roughness = spec_roughness;
        dst->amp_roughness = amp_roughness;
        dst->max_interior_spec_jump = max_spec_jump;
        dst->max_interior_hf_erb_burst = max_hf_erb_burst;
        dst->max_interior_full_erb_burst = max_full_erb_burst;
        dst->max_interior_up_erb_jump = max_up_erb_jump;
        dst->max_interior_dc_thump = max_dc_thump;
        dst->max_interior_erb_notch = max_erb_notch;
        dst->sub_rumble = sub_rumble;
        dst->interharm_ratio = interharm_ratio;
        dst->interharm_peak = has_inter
            ? ((s_i[19] > 0) ? (s_f[23] / (float)s_i[19]) : ((s_i[20] > 0) ? (s_f[24] / (float)s_i[20]) : 0.0f))
            : 0.0f;
        const float ef = (s_i[11] > 0) ? (s_f[10] / (float)s_i[11]) : 0.0f;
        const float ec = (s_i[11] > 0) ? (s_f[11] / (float)s_i[11]) : 0.0f;
        const float sf = (s_i[12] > 0) ? (s_f[12] / (float)s_i[12]) : ef;
        const float sc = (s_i[12] > 0) ? (s_f[13] / (float)s_i[12]) : ec;
        const float ebf = (s_i[15] > 0) ? (s_f[21] / (float)s_i[15]) : 0.0f;
        const float sbf = (s_i[16] > 0) ? (s_f[22] / (float)s_i[16]) : ebf;
        dst->early_flatness = ef;
        dst->early_crest = ec;
        dst->sust_flatness = sf;
        dst->sust_crest = sc;
        dst->early_band_flatness = ebf;
        dst->sust_band_flatness = sbf;
        dst->att_centroid = att_c;
        dst->early_centroid = early_c;
        dst->sust_centroid = sust_c;
        dst->centroid_drop = att_c - sust_c;
    }
    __syncthreads();

    // ------------------------------------------------------------------------
    // Stage B2: Chroma Vector, sust_fine_spec[48], & Comb Pitch (from g_mean_pow cached in s_u)
    // ------------------------------------------------------------------------
    {
        float* s_mp = (float*)s_u.stft.fft;       // 1,025 floats cached in SMEM
        float* s_chroma = s_u.stft.pow_dual;      // 12 floats (FP32, 0 FP64!)
        float* s_fine   = s_u.stft.pow_dual + 16; // 48 floats
        float l_tot_p = 0.0f;
        for (int b = tid; b < n_bins; b += bdim) {
            const float mp = g_mean_pow[b];
            s_mp[b] = mp;
            l_tot_p += mp;
        }
        if (tid < 12) s_chroma[tid] = 0.0f;
        if (tid < 48) s_fine[tid] = 0.0f;
        const float tot_p = block_reduce_sum(l_tot_p, s_red, tid, bdim);
        const int active_cnt = s_i[10];

        if (active_cnt > 0 && f0_f32 >= 40.0f) {
            if (tid < 12) {
                float acc = 0.0f;
                for (int b = 1; b < n_bins; ++b) {
                    if ((int)__ldg(&m->chroma_cls[b]) == tid) {
                        const float mp = fmaxf(s_mp[b], 0.0f);
                        acc += sqrtf(mp) * __ldg(&m->chroma_w[b]);
                    }
                }
                s_chroma[tid] = acc;
            } else if (tid < 60) {
                const int target_fbi = tid - 12;
                float acc = 0.0f;
                for (int b = 1; b < n_bins; ++b) {
                    if ((int)__ldg(&m->fine48_bin[b]) == target_fbi) {
                        acc += fmaxf(s_mp[b], 0.0f);
                    }
                }
                s_fine[target_fbi] = acc;
            }
            __syncthreads();

            if (tid < 32) {
                const float cv = (tid < 12) ? s_chroma[tid] : 0.0f;
                float n2 = cv * cv;
                #pragma unroll
                for (int off = 16; off > 0; off >>= 1) {
                    n2 += __shfl_xor_sync(0xFFFFFFFFu, n2, off);
                }
                if (tid < 12) {
                    const float cn = sqrtf(n2);
                    dst->chroma_vec[tid] = (cn > 1e-9f) ? (cv / cn) : 0.0f;
                }
            }

            if (tot_p > 1e-10f) {
                if (tid < 48) {
                    const float ratio = fmaxf(s_fine[tid] / fmaxf(tot_p, 1e-12f), 1e-6f);
                    float db = 10.0f * log10f(ratio);
                    if (db < -50.0f) db = -50.0f;
                    if (db > 0.0f) db = 0.0f;
                    dst->sust_fine_spec[tid] = db * 0.02f + 1.0f;
                }
                if (flag_is_ref) {
                    // Comb pitch across 125 candidates q = -20..=104 (reads s_mp from SMEM!)
                    const float df_hz = (float)sr / (float)m_main;
                    const float inv_df_hz = 1.0f / df_hz;
                    const float nyq_hz = (float)sr * 0.45f;
                    float score = 0.0f;
                    float st_val = 0.0f;
                    if (tid < 125) {
                        const int q = -20 + tid;
                        const float st = (float)q * 0.25f;
                        st_val = st;
                        const float fc = f0_f32 * exp2f(st * (1.0f / 12.0f));
                        if (fc >= 45.0f && fc * 2.0f < nyq_hz) {
                            auto comb_band = [&](float f_c) -> float {
                                if (f_c >= nyq_hz || f_c < 30.0f) return 0.0f;
                                const float bw = fmaxf(f_c * 0.035f, df_hz * 0.65f);
                                int b0 = (int)floorf((f_c - bw) * inv_df_hz);
                                if (b0 < 1) b0 = 1;
                                int b1 = (int)ceilf((f_c + bw) * inv_df_hz);
                                if (b1 > n_bins - 1) b1 = n_bins - 1;
                                float pk = 0.0f;
                                for (int b = b0; b <= b1; ++b) {
                                    const float mp = s_mp[b];
                                    if (mp > pk) pk = mp;
                                }
                                return pk;
                            };
                            const float h1 = comb_band(fc);
                            const float h2 = comb_band(2.0f * fc);
                            const float h3 = comb_band(3.0f * fc);
                            const float h4 = comb_band(4.0f * fc);
                            const float base_w = (fabsf(st) <= 0.50f) ? 1.15f : 1.0f;
                            score = base_w * (h1 + 0.70f * h2 + 0.50f * h3 + 0.35f * h4) / tot_p;
                        }
                        s_red[tid] = score;
                        s_red[128 + tid] = st_val;
                    }
                    __syncthreads();
                    if (tid == 0) {
                        float best_score = 0.0f, best_st = 0.0f;
                        for (int i = 0; i < 125; ++i) {
                            if (s_red[i] > best_score) {
                                best_score = s_red[i];
                                best_st = s_red[128 + i];
                            }
                        }
                        dst->tonal_pitch_st = best_st;
                        dst->tonal_strength = fminf(fmaxf(best_score, 0.0f), 1.0f);
                    }
                } else if (tid == 0) {
                    dst->tonal_pitch_st = 0.0f;
                    dst->tonal_strength = 0.0f;
                }
            } else {
                if (tid < 48) dst->sust_fine_spec[tid] = 0.0f;
                if (tid == 0) {
                    dst->tonal_pitch_st = 0.0f;
                    dst->tonal_strength = 0.0f;
                }
            }
        } else {
            if (tid < 12) dst->chroma_vec[tid] = 0.0f;
            if (tid < 48) dst->sust_fine_spec[tid] = 0.0f;
            if (tid == 0) {
                dst->tonal_pitch_st = 0.0f;
                dst->tonal_strength = 0.0f;
            }
        }
        __syncthreads();
    }

    // ------------------------------------------------------------------------
    // Stage C: Pitch-Adaptive Fine Onset RMS & fine_am_ring (loss.rs:722-820)
    // ------------------------------------------------------------------------
    {
        float* s_erms = s_u.stage_c.erms;
        const float gs_val = s_f[4];
        const float onset_sec_cap = fminf(gs_val, 0.220f);
        const float rise_sec_cap = fmaxf(fminf(gs_val, 0.95f), onset_sec_cap);
        const int e_hop = m->e_hop;
        const int e_win = m->e_win;

        int e_len = (int)llroundf(onset_sec_cap * (float)sr) + e_win;
        if (e_len > wav_len) e_len = wav_len;
        if (e_len < e_win + e_hop * 3) e_len = e_win + e_hop * 3;
        int n_eframes = (e_len - e_win) / e_hop + 1;
        if (n_eframes < 4) n_eframes = 4;
        if (n_eframes > RESID_FEAT_MAX_EFRAMES) n_eframes = RESID_FEAT_MAX_EFRAMES;

        int r_len = (int)llroundf(rise_sec_cap * (float)sr) + e_win;
        if (r_len > wav_len) r_len = wav_len;
        if (r_len < e_len) r_len = e_len;
        int n_rframes = (r_len - e_win) / e_hop + 1;
        if (n_rframes < n_eframes) n_rframes = n_eframes;
        if (n_rframes > 1024) n_rframes = 1024;

        const int take_r = (wav_len < r_len) ? wav_len : r_len;
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        const float inv_ewin = 1.0f / (float)e_win;
        float l_emax = 0.0f;
        for (int i = warp; i < n_rframes; i += n_warps) {
            const int s0 = i * e_hop;
            float sq = 0.0f;
            for (int j = lane; j < e_win; j += 32) {
                const int idx = s0 + j;
                const float v = (idx < take_r) ? __ldg(&wav[idx]) : 0.0f;
                sq += v * v;
            }
            const float sum_sq = warp_reduce_sum(sq);
            if (lane == 0) {
                const float r = sqrtf(sum_sq * inv_ewin + 1e-9f);
                s_erms[i] = r;
                if (r > l_emax) l_emax = r;
            }
        }
        const float e_rms_max = block_reduce_max(l_emax, s_red, tid, bdim);

        if (tid == 0) {
            const float glob_rms_peak = fmaxf(fmaxf(s_f[3], e_rms_max), 1e-6f);
            for (int i = 0; i < n_eframes; ++i) {
                dst->onset_rms_fine[i] = s_erms[i] / glob_rms_peak;
            }
            dst->n_eframes = n_eframes;

            const float early_cap = fminf(gs_val, 0.250f);
            int early_win_n = (int)llroundf(early_cap * (float)sr / (float)e_hop);
            if (early_win_n < 4) early_win_n = 4;
            if (early_win_n > n_rframes) early_win_n = n_rframes;
            float early_peak = 1e-6f;
            for (int i = 0; i < early_win_n; ++i) {
                if (s_erms[i] > early_peak) early_peak = s_erms[i];
            }
            float init_energy = 0.0f;
            const int ie_n = (early_win_n < 4) ? early_win_n : 4;
            for (int i = 0; i < ie_n; ++i) {
                const float er = s_erms[i] / early_peak;
                if (er > init_energy) init_energy = er;
            }
            const float hi_thresh = (init_energy >= 0.20f) ? 0.50f : 0.75f;
            const float ms_per_ehop = 1000.0f * (float)e_hop / (float)sr;
            float t10_ms = 0.0f;
            for (int i = 0; i < early_win_n; ++i) {
                if ((s_erms[i] / early_peak) >= 0.10f) { t10_ms = (float)i * ms_per_ehop; break; }
            }
            float thi_ms = (float)early_win_n * ms_per_ehop;
            for (int i = 0; i < early_win_n; ++i) {
                if ((s_erms[i] / early_peak) >= hi_thresh) { thi_ms = (float)i * ms_per_ehop; break; }
            }
            float onset_rise_ms = fmaxf(thi_ms - t10_ms, 0.0f);
            if (init_energy >= 0.20f && onset_rise_ms > 8.0f) {
                const float cap = 3.0f + (1.0f - fminf(init_energy, 1.0f)) * 6.0f;
                if (onset_rise_ms > cap) onset_rise_ms = cap;
            }
            dst->onset_rise_ms = onset_rise_ms;
        }
        __syncthreads();

        // Fine sub-frame AM ringing energy on 1.45 ms RMS (global 12..42 Hz + local sub-bands & peaks)
        float fine_am_ring = 0.0f;
        float fine_am_rms_lo = 0.0f;
        float fine_am_rms_mid = 0.0f;
        float fine_am_rms_hi = 0.0f;
        float fine_am_pk_lo = 0.0f;
        float fine_am_pk_mid = 0.0f;
        float fine_am_pk_hi = 0.0f;
        if (n_rframes >= 32) {
            const float e_fps = (float)sr / (float)e_hop;
            int skip_att = n_rframes / 8;
            const int cap_att = (int)(0.04f * e_fps);
            if (cap_att < skip_att) skip_att = cap_att;
            const int n_sl = n_rframes - skip_att;
            if (n_sl >= 24) {
                float* s_fwork = s_u.stage_c.fwork;
                const float glob_rms_peak = fmaxf(fmaxf(s_f[3], e_rms_max), 1e-6f);
                const float inv_grp = 1.0f / glob_rms_peak;
                const float n_f = (float)n_sl;
                const float mean_t = 0.5f * (n_f - 1.0f);
                float l_sy = 0.0f, l_sty = 0.0f, l_dt2 = 0.0f;
                for (int i = tid; i < n_sl; i += bdim) {
                    const float y = s_erms[skip_att + i] * inv_grp;
                    const float dt = (float)i - mean_t;
                    l_sy += y;
                    l_sty += dt * y;
                    l_dt2 += dt * dt;
                }
                float sum_y = 0.0f, sum_ty = 0.0f, den = 0.0f, d_unused = 0.0f, d_unused2 = 0.0f, d_unused3 = 0.0f;
                block_reduce_sum6(l_sy, l_sty, l_dt2, 0.0f, 0.0f, 0.0f, s_red, tid, bdim, &sum_y, &sum_ty, &den, &d_unused, &d_unused2, &d_unused3);
                const float mean_y = sum_y / n_f;
                const float slope = (den > 1e-12f) ? (sum_ty / den) : 0.0f;
                const float intercept = mean_y - slope * mean_t;
                const float w_den = (float)(n_sl - 1);
                for (int i = tid; i < n_sl; i += bdim) {
                    const float y = s_erms[skip_att + i] * inv_grp;
                    const float detrended = y - (intercept + slope * (float)i);
                    const float w = 0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / w_den);
                    s_fwork[i] = detrended * w;
                }
                __syncthreads();

                const int n_fbins = n_sl / 2 + 1;
                const float f_df = e_fps / (float)n_sl;
                float l_g2 = 0.0f, l_lo2 = 0.0f, l_mid2 = 0.0f, l_hi2 = 0.0f;
                float l_pk_lo2 = 0.0f, l_pk_mid2 = 0.0f, l_pk_hi2 = 0.0f;
                for (int b = tid; b < n_fbins; b += bdim) {
                    const float rf = (float)b * f_df;
                    if (rf >= 12.0f && rf <= 150.0f) {
                        const float ang_base = -2.0f * 3.14159265358979323846f * (float)b / (float)n_sl;
                        float re = 0.0f, im = 0.0f;
                        for (int i = 0; i < n_sl; ++i) {
                            float s, c;
                            sincosf(ang_base * (float)i, &s, &c);
                            const float x = s_fwork[i];
                            re += x * c;
                            im += x * s;
                        }
                        const float p2 = re * re + im * im;
                        if (rf <= 42.0f) l_g2 += p2;
                        if (rf < 30.0f) {
                            l_lo2 += p2;
                            if (p2 > l_pk_lo2) l_pk_lo2 = p2;
                        } else if (rf < 65.0f) {
                            l_mid2 += p2;
                            if (p2 > l_pk_mid2) l_pk_mid2 = p2;
                        } else {
                            l_hi2 += p2;
                            if (p2 > l_pk_hi2) l_pk_hi2 = p2;
                        }
                    }
                }
                float sum_g2 = 0.0f, sum_lo2 = 0.0f, sum_mid2 = 0.0f, sum_hi2 = 0.0f, d_u4 = 0.0f, d_u5 = 0.0f;
                block_reduce_sum6(l_g2, l_lo2, l_mid2, l_hi2, 0.0f, 0.0f, s_red, tid, bdim, &sum_g2, &sum_lo2, &sum_mid2, &sum_hi2, &d_u4, &d_u5);
                float pk_lo2 = 0.0f, pk_mid2 = 0.0f;
                block_reduce_max2(l_pk_lo2, l_pk_mid2, s_red, tid, bdim, &pk_lo2, &pk_mid2);
                const float pk_hi2 = block_reduce_max(l_pk_hi2, s_red, tid, bdim);
                if (tid == 0) {
                    const float g_norm = fmaxf((float)n_sl * 0.612f, 1.0f);
                    const float l_norm = g_norm * fmaxf(mean_y, 0.08f);
                    fine_am_ring = fminf(sqrtf(sum_g2 * 2.0f) / g_norm, 1.0f);
                    fine_am_rms_lo = fminf(sqrtf(sum_lo2 * 2.0f) / l_norm, 1.0f);
                    fine_am_rms_mid = fminf(sqrtf(sum_mid2 * 2.0f) / l_norm, 1.0f);
                    fine_am_rms_hi = fminf(sqrtf(sum_hi2 * 2.0f) / l_norm, 1.0f);
                    fine_am_pk_lo = fminf(sqrtf(pk_lo2 * 2.0f) / l_norm, 1.0f);
                    fine_am_pk_mid = fminf(sqrtf(pk_mid2 * 2.0f) / l_norm, 1.0f);
                    fine_am_pk_hi = fminf(sqrtf(pk_hi2 * 2.0f) / l_norm, 1.0f);
                }
            }
        }
        if (tid == 0) {
            dst->fine_am_ring = fine_am_ring;
            dst->fine_am_rms_lo = fine_am_rms_lo;
            dst->fine_am_rms_mid = fine_am_rms_mid;
            dst->fine_am_rms_hi = fine_am_rms_hi;
            dst->fine_am_pk_lo = fine_am_pk_lo;
            dst->fine_am_pk_mid = fine_am_pk_mid;
            dst->fine_am_pk_hi = fine_am_pk_hi;
        }
        __syncthreads();
    }

    // ------------------------------------------------------------------------
    // Stage D: Short-Window Onset STFT (capped to 0..n_sframes <= 0.220s, Pow2 Radix-4)
    // ------------------------------------------------------------------------
    if (flag_fast_f1) {
        if (tid == 0) {
            dst->n_sframes = 0;
            dst->onset_post_flux_rms = 0.0f;
            dst->onset_post_flux_peak = 0.0f;
        }
        __syncthreads();
    } else {
        const float gs_val = s_f[4];
        const float onset_sec_cap = fminf(gs_val, 0.220f);
        const int s_hop = m->s_hop;
        const int s_win = m->s_win;
        const int s_nbins = m->s_nbins;
        const int m_short = m->m_short;

        int onset_samp_len = (int)llroundf(onset_sec_cap * (float)sr) + s_win;
        if (onset_samp_len > wav_len) onset_samp_len = wav_len;
        if (onset_samp_len < s_win + s_hop * 3) onset_samp_len = s_win + s_hop * 3;
        int n_sframes = (onset_samp_len - s_win) / s_hop + 1;
        if (n_sframes < 4) n_sframes = 4;
        if (n_sframes > RESID_FEAT_MAX_SFRAMES) n_sframes = RESID_FEAT_MAX_SFRAMES;
        const int take_s = (wav_len < onset_samp_len) ? wav_len : onset_samp_len;

        float* sp0 = s_u.stft.pow_dual;
        float* sp1 = s_u.stft.pow_dual + s_nbins;
        float s_glob_ref_local = 1e-8f;

        for (int f_pair = 0; f_pair < n_sframes; f_pair += 2) {
            const int f0_idx = f_pair;
            const int f1_idx = f_pair + 1;
            const bool has_f1 = (f1_idx < n_sframes);
            const int s0_0 = f0_idx * s_hop;
            const int s0_1 = f1_idx * s_hop;

            for (int i = tid; i < m_short; i += bdim) {
                if (i < s_win) {
                    const float w = __ldg(&m->s_window[i]);
                    const float x0 = ((s0_0 + i < take_s) ? __ldg(&wav[s0_0 + i]) : 0.0f) * w;
                    const float x1 = (has_f1 && (s0_1 + i < take_s)) ? (__ldg(&wav[s0_1 + i]) * w) : 0.0f;
                    s_u.stft.fft[i] = c_make(x0, x1);
                } else {
                    s_u.stft.fft[i] = c_make(0.0f, 0.0f);
                }
            }
            __syncthreads();

            smem_fft_radix2(s_u.stft.fft, m_short, +1, tid, bdim);

            for (int k = tid; k < s_nbins; k += bdim) {
                if (k == 0) {
                    const float2 z0 = s_u.stft.fft[0];
                    sp0[0] = z0.x * z0.x;
                    sp1[0] = z0.y * z0.y;
                } else {
                    const float2 a = s_u.stft.fft[k];
                    const float2 b = s_u.stft.fft[m_short - k];
                    const float x0_re = 0.5f * (a.x + b.x);
                    const float x0_im = 0.5f * (a.y - b.y);
                    const float x1_re = 0.5f * (a.y + b.y);
                    const float x1_im = 0.5f * (b.x - a.x);
                    sp0[k] = x0_re * x0_re + x0_im * x0_im;
                    sp1[k] = x1_re * x1_re + x1_im * x1_im;
                }
            }
            __syncthreads();

            if (tid < 9) {
                const int b0 = m->s_band_b0[tid];
                const int b1 = m->s_band_b1[tid];
                float sum0 = 0.0f;
                for (int b = b0; b < b1; ++b) sum0 += sp0[b];
                if (sum0 > s_glob_ref_local) s_glob_ref_local = sum0;
                g_rs_bpow[f0_idx * 9 + tid] = sum0;

                if (has_f1) {
                    float sum1 = 0.0f;
                    for (int b = b0; b < b1; ++b) sum1 += sp1[b];
                    if (sum1 > s_glob_ref_local) s_glob_ref_local = sum1;
                    g_rs_bpow[f1_idx * 9 + tid] = sum1;
                }
            }
            __syncthreads();
        }

        const float s_glob_ref = block_reduce_max(s_glob_ref_local, s_red, tid, bdim);
        const float inv_s_glob_ref = 1.0f / s_glob_ref;

        // Parallelize per-frame dB normalization across threads 0..n_sframes-1
        float l_max_fmx = 0.0f;
        if (tid < n_sframes) {
            const int f = tid;
            float f_mx = 0.0f;
            #pragma unroll
            for (int bi = 0; bi < 9; ++bi) {
                const float v = g_rs_bpow[f * 9 + bi];
                if (v > f_mx) f_mx = v;
                float db = 10.0f * log10f(fmaxf(v * inv_s_glob_ref, 1e-6f));
                if (db < -50.0f) db = -50.0f;
                if (db > 0.0f) db = 0.0f;
                dst->onset_spec_fine[f * 9 + bi] = db * 0.02f + 1.0f;
            }
            l_max_fmx = f_mx;
            g_s_fmax[f] = f_mx;
            const float inv_denom = 1.0f / fmaxf(f_mx, 1e-8f);
            #pragma unroll
            for (int bi = 0; bi < 9; ++bi) {
                float db = 10.0f * log10f(fmaxf(g_rs_bpow[f * 9 + bi] * inv_denom, 1e-6f));
                if (db < -50.0f) db = -50.0f;
                if (db > 0.0f) db = 0.0f;
                g_s_shape[f * 9 + bi] = db * 0.02f + 1.0f;
            }
        }
        const float max_s_frame_max = block_reduce_max(l_max_fmx, s_red, tid, bdim);

        if (tid == 0) {
            dst->n_sframes = n_sframes;
            const float s_thresh = max_s_frame_max * 0.02f;
            float active_sq = 0.0f, post_peak = 0.0f;
            int active_cnt = 0;
            for (int f = 0; f < n_sframes - 1; ++f) {
                float sum_w = 0.0f;
                for (int bi = 0; bi < 9; ++bi) {
                    const float d = g_s_shape[(f + 1) * 9 + bi] - g_s_shape[f * 9 + bi];
                    sum_w += d * d * m->short_weights[bi];
                }
                const float flux_raw = sqrtf(sum_w + 1e-9f);
                const bool valid = (g_s_fmax[f] >= s_thresh && g_s_fmax[f + 1] >= s_thresh);
                if (valid) {
                    dst->onset_flux_seq[f] = flux_raw;
                    active_sq += flux_raw * flux_raw;
                    active_cnt++;
                    if (flux_raw > post_peak) post_peak = flux_raw;
                } else {
                    dst->onset_flux_seq[f] = 0.0f;
                }
            }
            dst->onset_post_flux_rms = (active_cnt > 0) ? sqrtf(active_sq / (float)active_cnt) : 0.0f;
            dst->onset_post_flux_peak = post_peak;
        }
        __syncthreads();
    }

    // ------------------------------------------------------------------------
    // Stage E: Mid-Note 20ms Smoothness & 10ms 2nd-Diff Click Guard (loss.rs:1153-1321)
    // Use s_fft as shared temp for env20 / d2_env / d2_peak
    // ------------------------------------------------------------------------
    {
        float* s_env20 = s_u.stage_e.env20;
        float* s_d2_env = s_u.stage_e.d2_env;
        float* s_d2_pk = s_u.stage_e.d2_pk;
        float* s_tmp = s_u.stage_e.tmp;

        const float gate_s = s_f[5];
        const int hop_20 = (sr >= 50u) ? (int)(sr / 50u) : 1;
        int i0_20 = (int)llroundf(0.015f * (float)sr);
        if (i0_20 > wav_len) i0_20 = wav_len;
        int i1_20 = (last_aud_f > 0) ? ((last_aud_f + 1) * hop) : 0;
        if (i1_20 > wav_len) i1_20 = wav_len;
        const int gate_samp = (int)llroundf(gate_s * (float)sr);
        const int gate_knee_bin = (gate_samp >= i0_20) ? ((gate_samp - i0_20) / hop_20) : -10;

        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        const int n_20 = (i1_20 > i0_20) ? ((i1_20 - i0_20) / hop_20) : 0;
        const int n_20_cap = (n_20 > 512) ? 512 : n_20;
        const float inv_hop20 = 1.0f / (float)hop_20;
        for (int k = warp; k < n_20_cap; k += n_warps) {
            const int a = i0_20 + k * hop_20;
            float sq = 0.0f;
            for (int j = lane; j < hop_20; j += 32) {
                const float v = __ldg(&wav[a + j]);
                sq += v * v;
            }
            const float sum_sq = warp_reduce_sum(sq);
            if (lane == 0) {
                s_env20[k] = sqrtf(sum_sq * inv_hop20 + 1e-10f);
            }
        }

        const int hop_10 = (sr >= 400u) ? (int)(sr / 100u) : 4;
        const int d2_step = (int)llroundf((float)sr * (1.0f / 11025.0f));
        const int d2_s = (d2_step > 1) ? d2_step : 1;
        const int n_10 = (i1_20 > i0_20 + hop_10 * 3) ? ((i1_20 - i0_20) / hop_10) : 0;
        const int n_10_cap = (n_10 > 512) ? 512 : n_10;
        for (int k = warp; k < n_10_cap; k += n_warps) {
            int a = i0_20 + k * hop_10;
            if (a < 2 * d2_s) a = 2 * d2_s;
            int b_end = a + hop_10;
            if (b_end > wav_len) b_end = wav_len;
            if (b_end <= a) {
                if (lane == 0) {
                    s_d2_env[k] = 0.0f;
                    s_d2_pk[k] = 0.0f;
                }
            } else {
                float sq = 0.0f, pk = 0.0f;
                for (int i = a + lane; i < b_end; i += 32) {
                    const float d2 = __ldg(&wav[i]) - 2.0f * __ldg(&wav[i - d2_s]) + __ldg(&wav[i - 2 * d2_s]);
                    sq += d2 * d2;
                    const float ad = fabsf(d2);
                    if (ad > pk) pk = ad;
                }
                const float sum_sq = warp_reduce_sum(sq);
                const float max_pk = warp_reduce_max(pk);
                if (lane == 0) {
                    s_d2_env[k] = sqrtf(sum_sq / (float)(b_end - a) + 1e-11f);
                    s_d2_pk[k] = max_pk;
                }
            }
        }
        __syncthreads();

        if (tid == 0) {
            float max_spike = 0.0f, max_step = 0.0f, mean_step = 0.0f, max_rms_dropout = 0.0f;
            if (n_20_cap >= 3) {
                float max_e20 = 0.0f;
                for (int k = 0; k < n_20_cap; ++k) if (s_env20[k] > max_e20) max_e20 = s_env20[k];
                float p90 = dev_percentile_active(s_env20, n_20_cap, 90, 100, 0.05f, s_tmp);
                p90 = fmaxf(fmaxf(p90, max_e20 * 0.25f), 1e-6f);
                for (int i = 1; i < n_20_cap - 1; ++i) {
                    const float sp = fmaxf(s_env20[i] - 0.5f * (s_env20[i - 1] + s_env20[i + 1]), 0.0f) / p90;
                    if (sp > max_spike) max_spike = sp;
                }
                float step_sum = 0.0f;
                int step_cnt = 0;
                for (int i = 1; i < n_20_cap; ++i) {
                    if (gate_knee_bin >= 0 && (i == gate_knee_bin || i == gate_knee_bin + 1)) continue;
                    const float st = fabsf(s_env20[i] - s_env20[i - 1]) / p90;
                    if (st > max_step) max_step = st;
                    step_sum += st;
                    step_cnt += 1;
                }
                if (step_cnt > 0) mean_step = step_sum / (float)step_cnt;
                if (gate_knee_bin >= 0) {
                    const int gate_end = (gate_knee_bin < n_20_cap) ? gate_knee_bin : n_20_cap;
                    const float min_bridge = 0.12f * p90;
                    for (int i = 1; i < gate_end; ++i) {
                        if (i + 1 < gate_end) {
                            const float bridge1 = fminf(s_env20[i - 1], s_env20[i + 1]);
                            if (bridge1 >= min_bridge && bridge1 > s_env20[i]) {
                                const float dip = bridge1 - s_env20[i];
                                const float dip_frac = fminf(fmaxf(dip / bridge1, 0.0f), 1.0f);
                                const float sc = (dip / p90) * dip_frac * dip_frac;
                                if (sc > max_rms_dropout) max_rms_dropout = sc;
                            }
                        }
                        if (i + 2 < gate_end) {
                            const float bridge2 = fminf(s_env20[i - 1], s_env20[i + 2]);
                            const float cur2 = fmaxf(s_env20[i], s_env20[i + 1]);
                            if (bridge2 >= min_bridge && bridge2 > cur2) {
                                const float dip = bridge2 - cur2;
                                const float dip_frac = fminf(fmaxf(dip / bridge2, 0.0f), 1.0f);
                                const float sc = (dip / p90) * dip_frac * dip_frac;
                                if (sc > max_rms_dropout) max_rms_dropout = sc;
                            }
                        }
                    }
                }
            }

            float max_hf_burst = 0.0f, max_sample_click = 0.0f;
            if (n_10_cap >= 3) {
                const float d2_med = fmaxf(dev_percentile_active(s_d2_env, n_10_cap, 50, 100, 0.05f, s_tmp), 1e-6f);
                const float d2_p95 = fmaxf(dev_percentile_active(s_d2_env, n_10_cap, 95, 100, 0.05f, s_tmp), d2_med);
                if (d2_p95 > 1e-5f) {
                    for (int k = 1; k < n_10_cap - 1; ++k) {
                        const float nb = fmaxf(0.5f * (s_d2_env[k - 1] + s_d2_env[k + 1]), d2_med * 0.20f);
                        const float burst = fmaxf(s_d2_env[k] - nb, 0.0f) / d2_med;
                        if (burst > max_hf_burst) max_hf_burst = burst;
                    }
                }
                const float d2pk_med = fmaxf(dev_percentile_active(s_d2_pk, n_10_cap, 50, 100, 0.05f, s_tmp), 1e-6f);
                const float d2pk_p95 = fmaxf(dev_percentile_active(s_d2_pk, n_10_cap, 95, 100, 0.05f, s_tmp), d2pk_med);
                if (d2pk_p95 > 1e-5f) {
                    for (int k = 1; k < n_10_cap - 1; ++k) {
                        const float nb = fmaxf(0.5f * (s_d2_pk[k - 1] + s_d2_pk[k + 1]), d2pk_med * 0.20f);
                        const float cburst = fmaxf(s_d2_pk[k] - nb, 0.0f) / d2pk_med;
                        if (cburst > max_sample_click) max_sample_click = cburst;
                    }
                }
            }
            dst->max_interior_spike = max_spike;
            dst->max_interior_step = max_step;
            dst->mean_interior_step = mean_step;
            dst->max_interior_hf_burst = max_hf_burst;
            dst->max_interior_sample_click = max_sample_click;
            dst->max_interior_rms_dropout = max_rms_dropout;
        }
        __syncthreads();
    }

    // ------------------------------------------------------------------------
    // Stage F: AM-Flutter (8..25 Hz) & Single-Tick Vibrato (loss.rs:817-1029)
    // ------------------------------------------------------------------------
    {
        float* s_vbuf   = s_u.stage_f.vbuf;
        float* s_vmag   = s_u.stage_f.vmag;
        float* s_f_inst = s_u.stage_f.f_inst;
        int*   s_f_idxs = s_u.stage_f.f_idxs;
        float* s_cents  = s_u.stage_f.cents;
        float* s_vwork  = s_u.stage_f.vwork;
        float* s_vp2    = s_u.stage_f.vp2;

        // F1: Fast (8..25 Hz) and Slow (2.5..8.0 Hz) AM-Tremolo (linearly-detrended sustain+release envelope DFT)
        float am_mod_fast = 0.0f;
        float am_mod_slow = 0.0f;
        if (last_aud_f >= sust_s0 + 8) {
            const int n_am = last_aud_f - sust_s0;
            const float n_f = (float)n_am;
            const float inv_n = 1.0f / n_f;
            const float mean_t = 0.5f * (n_f - 1.0f);
            const float den = n_f * (n_f * n_f - 1.0f) * (1.0f / 12.0f);
            float l_sy = 0.0f, l_sty = 0.0f;
            for (int i = tid; i < n_am; i += bdim) {
                const float y = s_norm_rms[sust_s0 + i];
                l_sy += y;
                l_sty += ((float)i - mean_t) * y;
            }
            float sum_y = 0.0f, sum_ty = 0.0f, d_unused = 0.0f;
            block_reduce_sum2_max1(l_sy, l_sty, 0.0f, s_red, tid, bdim, &sum_y, &sum_ty, &d_unused);
            const float slope = (den > 1e-12f) ? (sum_ty / den) : 0.0f;
            const float intercept = sum_y * inv_n - slope * mean_t;
            const float w_den = (n_am > 1) ? (float)(n_am - 1) : 1.0f;
            for (int i = tid; i < n_am; i += bdim) {
                const float detrended = s_norm_rms[sust_s0 + i] - (intercept + slope * (float)i);
                const float w = (n_am > 1) ? (0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / w_den)) : 1.0f;
                s_vwork[i] = detrended * w;
            }
            __syncthreads();

            const int n_abins = n_am / 2 + 1;
            const float a_df = (float)RESID_PAL_FPS / (float)n_am;
            float l_a2 = 0.0f;
            float l_s2 = 0.0f;
            if (tid < n_abins) {
                const float af = (float)tid * a_df;
                if ((af >= 2.5f && af < 8.0f) || (af >= 8.0f && af <= 25.0f)) {
                    const float ang_base = -2.0f * 3.14159265358979323846f * (float)tid / (float)n_am;
                    float re = 0.0f, im = 0.0f;
                    for (int i = 0; i < n_am; ++i) {
                        float s, c;
                        __sincosf(ang_base * (float)i, &s, &c);
                        const float x = s_vwork[i];
                        re += x * c;
                        im += x * s;
                    }
                    const float p2 = re * re + im * im;
                    if (af < 8.0f) l_s2 = p2;
                    else l_a2 = p2;
                }
            }
            float sum_a2, sum_s2, dum_m;
            block_reduce_sum2_max1(l_a2, l_s2, 0.0f, s_red, tid, bdim, &sum_a2, &sum_s2, &dum_m);
            if (tid == 0) {
                const float am_norm = fmaxf((float)n_am * 0.612f, 1.0f);
                am_mod_fast = fminf(sqrtf(sum_a2 * 2.0f) / am_norm, 1.0f);
                am_mod_slow = fminf(sqrtf(sum_s2 * 2.0f) / am_norm, 1.0f);
            }
        }
        if (tid == 0) {
            dst->am_mod_fast = am_mod_fast;
            dst->am_mod_slow = am_mod_slow;
        }
        __syncthreads();

        // F2: Single-Tick Vibrato (across all audible frames incl. release tail & short notes)
        const int pitch_s0 = s_i[13];
        int vib_s0 = att_end + 2;
        if (vib_s0 < pitch_s0) vib_s0 = pitch_s0;

        float sust_vib_cents = 0.0f, max_win_vib_cents = 0.0f, late_vib_cents = 0.0f;
        float fast_vib_cents = 0.0f, vib_rate_hz = 0.0f, p95_pitch_dev_cents = 0.0f;

        if (!flag_pitch_static) {
        const float min_vib_hz = 3.0f * ((float)sr / (float)(m->v_win > 0 ? m->v_win : 1));
        float best_h_raw = 0.0f;
        for (int h_i = 0; h_i < 5; ++h_i) {
            const float fh = (float)(h_i + 1) * f0_f32;
            if (fh >= min_vib_hz && fh <= 3600.0f && m->harm_b0[h_i] >= 0) {
                const float v = s_f[14 + h_i];
                if (v > best_h_raw) best_h_raw = v;
            }
        }
        int v_target_idx = -1;
        if (best_h_raw > 0.0f) {
            const float thresh = best_h_raw * 0.25f;
            for (int h_i = 0; h_i < 5; ++h_i) {
                const float fh = (float)(h_i + 1) * f0_f32;
                if (fh >= min_vib_hz && fh <= 3600.0f && m->harm_b0[h_i] >= 0 && s_f[14 + h_i] >= thresh) {
                    v_target_idx = h_i;
                    break;
                }
            }
        }
        if (v_target_idx < 0) {
            v_target_idx = 0;
            for (int oi = 0; oi < 5; ++oi) {
                const int h_i = (oi == 0) ? 0 : (oi == 1) ? 2 : (oi == 2) ? 1 : (oi == 3) ? 4 : 3;
                const float fh = (float)(h_i + 1) * f0_f32;
                if (fh >= min_vib_hz && fh <= 3600.0f) {
                    v_target_idx = h_i;
                    break;
                }
            }
        }
        const int v_lo_b = m->v_lo_b[v_target_idx];
        const int v_hi_b = m->v_hi_b[v_target_idx];

        if (m->vib_valid != 0 && n_frames >= pitch_s0 + 6 && v_hi_b > v_lo_b + 1) {
            const int v_win = m->v_win;
            const int v_fft_len = m->v_fft_len;
            const int b_start = (v_lo_b > 0) ? (v_lo_b - 1) : 0;
            const int b_end = (v_hi_b + 1 <= v_fft_len / 2) ? (v_hi_b + 1) : (v_fft_len / 2);
            const int k_bins = b_end - b_start + 1;
            const float df_v = (float)sr / (float)v_fft_len;
            const float min_pk_scale = 0.12f * 0.353553f * (float)v_win;

            if (tid == 0) s_i[20] = 0; // n_fi
            __syncthreads();

            for (int f = pitch_s0; f < n_frames; ++f) {
                if (s_norm_rms[f] < 0.04f) continue;
                int s0 = f * hop - ((v_win - hop) >> 1);
                if (s0 < 0) s0 = 0;
                if (s0 + v_win > wav_len) break;

                float lsq_j = 0.0f;
                for (int j = tid; j < v_win; j += bdim) {
                    const float v = __ldg(&wav[s0 + j]);
                    lsq_j += v * v;
                    s_vbuf[j] = v * __ldg(&m->v_hann[j]);
                }
                const float lsq_sum = block_reduce_sum(lsq_j, s_red, tid, bdim);
                if (tid == 0) s_f[19] = fmaxf(sqrtf(lsq_sum / (float)v_win), 1e-9f);
                __syncthreads();

                for (int kb = tid; kb < k_bins; kb += bdim) {
                    const int b = b_start + kb;
                    const float w = 2.0f * 3.14159265358979323846f * (float)b / (float)v_fft_len;
                    float sw, cw;
                    __sincosf(w, &sw, &cw);
                    const float coeff = 2.0f * cw;
                    float s1 = 0.0f, s2 = 0.0f;
                    for (int j = 0; j < v_win; ++j) {
                        const float s0 = s_vbuf[j] + coeff * s1 - s2;
                        s2 = s1;
                        s1 = s0;
                    }
                    const float re = s1 - s2 * cw;
                    const float im = s2 * sw;
                    s_vmag[kb] = sqrtf(re * re + im * im);
                }
                __syncthreads();

                if (tid == 0) {
                    int pk_kb = v_lo_b - b_start;
                    float pk_val = -1.0f;
                    for (int kb = (v_lo_b - b_start); kb <= (v_hi_b - b_start); ++kb) {
                        if (s_vmag[kb] > pk_val) {
                            pk_val = s_vmag[kb];
                            pk_kb = kb;
                        }
                    }
                    const int pk_abs = b_start + pk_kb;
                    const bool is_interior = (pk_abs > v_lo_b)
                        && (pk_abs < v_hi_b)
                        && (pk_kb > 0)
                        && (pk_kb + 1 < k_bins)
                        && (pk_val > s_vmag[pk_kb - 1])
                        && (pk_val > s_vmag[pk_kb + 1]);
                    if (is_interior && pk_val >= min_pk_scale * s_f[19]) {
                        const float ym1 = logf(fmaxf(s_vmag[pk_kb - 1], 1e-7f));
                        const float y0  = logf(fmaxf(pk_val, 1e-7f));
                        const float yp1 = logf(fmaxf(s_vmag[pk_kb + 1], 1e-7f));
                        const float denom = ym1 - 2.0f * y0 + yp1;
                        float delta = 0.0f;
                        if (fabsf(denom) > 1e-6f) {
                            delta = 0.5f * (ym1 - yp1) / denom;
                            if (delta < -0.5f) delta = -0.5f;
                            if (delta > 0.5f) delta = 0.5f;
                        }
                        const int idx = s_i[20];
                        if (idx < 256) {
                            s_f_inst[idx] = ((float)pk_abs + delta) * df_v;
                            s_f_idxs[idx] = f;
                            s_i[20] = idx + 1;
                        }
                    }
                }
                __syncthreads();
            }

            const int n_fi = s_i[20];
            if (n_fi >= 6) {
                if (tid == 0) {
                    for (int i = 0; i < n_fi; ++i) s_vwork[i] = s_f_inst[i];
                    for (int i = 1; i < n_fi; ++i) {
                        float k = s_vwork[i];
                        int j = i - 1;
                        while (j >= 0 && s_vwork[j] > k) { s_vwork[j + 1] = s_vwork[j]; --j; }
                        s_vwork[j + 1] = k;
                    }
                    const float f_med = (n_fi & 1)
                        ? s_vwork[n_fi / 2]
                        : 0.5f * (s_vwork[n_fi / 2 - 1] + s_vwork[n_fi / 2]);
                    s_f[24] = f_med;
                    if (f_med > 35.0f) {
                        for (int i = 0; i < n_fi; ++i) {
                            const float ct = 1200.0f * log2f(fmaxf(s_f_inst[i] / f_med, 1e-3f));
                            s_cents[i] = ct;
                            s_vwork[i] = fabsf(ct);
                        }
                        for (int i = 1; i < n_fi; ++i) {
                            float k = s_vwork[i];
                            int j = i - 1;
                            while (j >= 0 && s_vwork[j] > k) { s_vwork[j + 1] = s_vwork[j]; --j; }
                            s_vwork[j + 1] = k;
                        }
                        s_f[25] = fminf(s_vwork[((n_fi - 1) * 95) / 100], 240.0f);
                        int vib_off = n_fi;
                        for (int i = 0; i < n_fi; ++i) {
                            if (s_f_idxs[i] >= vib_s0) { vib_off = i; break; }
                        }
                        s_i[21] = vib_off;
                    }
                }
                __syncthreads();

                const float f_med = s_f[24];
                if (f_med > 35.0f) {
                    p95_pitch_dev_cents = s_f[25];
                    const int vib_off = s_i[21];
                    const int vib_len = n_fi - vib_off;
                    if (vib_len >= 8) {
                        dev_measure_vib_bands(
                            s_cents + vib_off, vib_len, s_vwork, s_vp2, s_red, tid, bdim,
                            &sust_vib_cents, &fast_vib_cents, &vib_rate_hz
                        );
                        const int half_off = vib_len / 2;
                        if (vib_len - half_off >= 6) {
                            float dum_f, dum_r;
                            dev_measure_vib_bands(
                                s_cents + vib_off + half_off, vib_len - half_off, s_vwork, s_vp2, s_red, tid, bdim,
                                &late_vib_cents, &dum_f, &dum_r
                            );
                        } else {
                            late_vib_cents = sust_vib_cents;
                        }
                        const int win_w = (12 < vib_len) ? 12 : vib_len;
                        max_win_vib_cents = sust_vib_cents;
                        if (vib_len >= win_w) {
                            // Evaluate all sliding windows in parallel (1 thread per window position, 0 loop barriers!)
                            const int n_steps = (vib_len - win_w) / 2 + 1;
                            const bool has_tail = (vib_len > win_w && ((vib_len - win_w) & 1) != 0);
                            const int n_wins = n_steps + (has_tail ? 1 : 0);
                            float l_max_wv = 0.0f;
                            if (tid < n_wins && win_w >= 6) {
                                const int pos = (tid < n_steps) ? (tid * 2) : (vib_len - win_w);
                                const float* c_sl = s_cents + vib_off + pos;
                                float sum_c = 0.0f;
                                for (int i = 0; i < win_w; ++i) sum_c += c_sl[i];
                                const float mean_c = sum_c / (float)win_w;
                                const float denom = (float)(win_w - 1);
                                const float c_df = (float)RESID_PAL_FPS / (float)win_w;
                                const int wb_n = win_w / 2 + 1;
                                float sum_slow2 = 0.0f;
                                for (int b = 1; b < wb_n; ++b) {
                                    const float cf = (float)b * c_df;
                                    if (cf >= 1.8f && cf <= 9.0f) {
                                        const float ang_base = -2.0f * 3.14159265358979323846f * (float)b / (float)win_w;
                                        float re = 0.0f, im = 0.0f;
                                        for (int i = 0; i < win_w; ++i) {
                                            const float w = 0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / denom);
                                            const float x = (c_sl[i] - mean_c) * w;
                                            float s, c;
                                            __sincosf(ang_base * (float)i, &s, &c);
                                            re += x * c;
                                            im += x * s;
                                        }
                                        sum_slow2 += re * re + im * im;
                                    }
                                }
                                const float norm_d = fmaxf((float)win_w * 0.612f, 1.0f);
                                l_max_wv = fminf(sqrtf(sum_slow2 * 2.0f) / norm_d, 240.0f);
                            }
                            const float win_max = block_reduce_max(l_max_wv, s_red, tid, bdim);
                            if (win_max > max_win_vib_cents) max_win_vib_cents = win_max;
                        }
                    }
                }
            }
        }
        } // end !flag_pitch_static

        if (tid == 0) {
            dst->sust_vib_cents = sust_vib_cents;
            dst->max_win_vib_cents = max_win_vib_cents;
            dst->late_vib_cents = late_vib_cents;
            dst->fast_vib_cents = fast_vib_cents;
            dst->vib_rate_hz = vib_rate_hz;
            dst->p95_pitch_dev_cents = p95_pitch_dev_cents;
        }
        __syncthreads();

        // Stage G: Time-Domain Pitch Periodicity (Normalized Zero-Mean ACF at T0 = sr / f0)
        if (flag_fast_f1) {
            if (tid == 0) {
                dst->early_acf = 0.0f;
                dst->sust_acf = 0.0f;
            }
            __syncthreads();
        } else {
            const float acf_gate_s = s_f[5];
            int e_acf_s0 = (int)llroundf(0.020f * (float)sr);
            if (e_acf_s0 > wav_len) e_acf_s0 = wav_len;
            int e_acf_s1 = (int)llroundf(fmaxf(fminf(acf_gate_s - 0.01f, 0.140f), 0.040f) * (float)sr);
            if (e_acf_s1 > wav_len) e_acf_s1 = wav_len;
            if (e_acf_s1 > e_acf_s0 + 6144) e_acf_s1 = e_acf_s0 + 6144;
            const float early_acf = dev_compute_acf_window(
                wav, wav_len, e_acf_s0, e_acf_s1, sr, f0_f32, s_u.acf_x, s_red, tid, bdim
            );

            int su_acf_s1 = (int)llroundf(acf_gate_s * (float)sr);
            if (su_acf_s1 > wav_len) su_acf_s1 = wav_len;
            const int min_su_len_a = (int)llroundf(0.060f * (float)sr);
            const int min_su_len_b = (int)ceilf(3.0f * (float)sr / fmaxf(f0_f32, 40.0f)) + 64;
            const int min_su_len = (min_su_len_a > min_su_len_b) ? min_su_len_a : min_su_len_b;
            int su_acf_s0 = sust_s0 * hop;
            const int su_floor = (su_acf_s1 > min_su_len) ? (su_acf_s1 - min_su_len) : 0;
            if (su_acf_s0 > su_floor) su_acf_s0 = su_floor;
            const int e_cap = (e_acf_s0 < su_acf_s1) ? e_acf_s0 : su_acf_s1;
            if (su_acf_s0 < e_cap) su_acf_s0 = e_cap;
            const int su_acf_s1_cap = (su_acf_s1 < su_acf_s0 + 6144) ? su_acf_s1 : (su_acf_s0 + 6144);
            const float sust_acf = dev_compute_acf_window(
                wav, wav_len, su_acf_s0, su_acf_s1_cap, sr, f0_f32, s_u.acf_x, s_red, tid, bdim
            );
            if (tid == 0) {
                dst->early_acf = early_acf;
                dst->sust_acf = sust_acf;
            }
            __syncthreads();
        }

        // --------------------------------------------------------------------
        // Stage H: Non-overlapping 1-Tick (20 ms) Spectral Alternation (50..6000 Hz)
        // --------------------------------------------------------------------
        const float tick_spec_flux = flag_skip_tick_flux
            ? 0.0f
            : dev_compute_tick_spec_flux(
                wav, wav_len, sr, hop, att_end, gate_f, last_aud_f, n_frames,
                s_norm_rms, sc, s_u.stage_h.fft, s_u.stage_h.prev, s_u.stage_h.m0,
                s_u.stage_h.m1, s_u.stage_h.val_f, s_red, s_i, tid, bdim
            );
        if (tid == 0) {
            dst->tick_spec_flux = tick_spec_flux;
        }
    }
}

struct MixSpecGpu {
    uint32_t layer_idx;
    uint32_t fixed_idx;
    float layer_gain;
    float inv_gain;
    float fixed_peak;
    float fixed_raw_peak;
};

// Matches shared_opt::mix_fixed_and_layer_vol in VRAM so Cross-SID screening & joint SA
// can evaluate many (layer, vol) combinations without D2H waveform copies or CPU FFTs.
extern "C" __global__ void resid_fp_mix_layers_batch(
    const float* __restrict__ layer_wavs,
    const float* __restrict__ layer_eps,
    const float* __restrict__ layer_raw_peaks,
    const float* __restrict__ fixed_wavs,
    const MixSpecGpu* __restrict__ specs,
    float* __restrict__ out_mixed,
    float* __restrict__ out_eps,
    float* __restrict__ out_raw_peaks,
    int n_mixes,
    int n_out,
    int n_fixed,
    int fixed_stride
) {
    const int m = (int)blockIdx.x;
    if (m >= n_mixes) return;
    const int tid = (int)threadIdx.x;
    const int bdim = (int)blockDim.x;

    const MixSpecGpu sp = specs[m];
    const float* __restrict__ layer_ptr = layer_wavs + (size_t)sp.layer_idx * (size_t)n_out;
    const float* __restrict__ fixed_ptr = fixed_wavs + (size_t)sp.fixed_idx * (size_t)fixed_stride;
    float* __restrict__ dst = out_mixed + (size_t)m * (size_t)n_out;

    float local_peak = 0.0f;
    for (int i = tid; i < n_out; i += bdim) {
        const float fv = (i < n_fixed) ? __ldg(&fixed_ptr[i]) : 0.0f;
        const float lv = __ldg(&layer_ptr[i]);
        const float v = (fv + sp.layer_gain * lv) * sp.inv_gain;
        dst[i] = v;
        const float av = fabsf(v);
        if (av > local_peak) local_peak = av;
    }

    __shared__ float s_red[64];
    const float peak = block_reduce_max(local_peak, s_red, tid, bdim);
    if (peak > 1.0f) {
        const float inv_p = 1.0f / peak;
        for (int i = tid; i < n_out; i += bdim) {
            dst[i] *= inv_p;
        }
    }
    if (tid == 0) {
        out_eps[m] = fmaxf(sp.fixed_peak, layer_eps[sp.layer_idx]);
        if (out_raw_peaks != nullptr) {
            float raw_pk = peak;
            if (sp.fixed_raw_peak > 0.0f) {
                raw_pk = fmaxf(raw_pk, sp.fixed_raw_peak * sp.inv_gain);
            }
            if (layer_raw_peaks != nullptr) {
                const float lpk = layer_raw_peaks[sp.layer_idx];
                if (lpk > 1.0f) {
                    raw_pk = fmaxf(raw_pk, lpk * sp.layer_gain * sp.inv_gain);
                }
            }
            out_raw_peaks[m] = raw_pk;
        }
    }
}

// ============================================================================
// Phase 2: GPU-Native Scalar Patch Loss Kernel (1 thread/note, 0 SMEM)
// Mirrors loss.rs::compute_patch_loss_ms + optional eval_fine_am_ring_penalty.
// ============================================================================

__constant__ float c_loss_att_ms[16] = {
    2.0f, 8.0f, 16.0f, 24.0f, 38.0f, 56.0f, 68.0f, 80.0f,
    100.0f, 250.0f, 500.0f, 800.0f, 1000.0f, 3000.0f, 5000.0f, 8000.0f
};

__constant__ float c_loss_erb_w[24] = {
    0.0204309064f, 0.0241456166f, 0.0278603269f, 0.0315750371f,
    0.0341753343f, 0.0364041605f, 0.0386329866f, 0.0408618128f,
    0.0438335810f, 0.0468053492f, 0.0497771174f, 0.0527488856f,
    0.0557206538f, 0.0579494799f, 0.0594353640f, 0.0601783061f,
    0.0586924220f, 0.0549777117f, 0.0497771174f, 0.0430906389f,
    0.0364041605f, 0.0304606241f, 0.0252600297f, 0.0208023774f
};

__constant__ float c_loss_erb_pk_w[24] = {
    0.4903417533f, 0.5794947994f, 0.6686478455f, 0.7578008915f,
    0.8202080238f, 0.8736998514f, 0.9271916790f, 0.9806835067f,
    1.0520059435f, 1.1233283804f, 1.1946508172f, 1.2659732541f,
    1.3372956909f, 1.3907875186f, 1.4264487370f, 1.4442793462f,
    1.4086181278f, 1.3194650817f, 1.1946508172f, 1.0341753343f,
    0.8736998514f, 0.7310549777f, 0.6062407132f, 0.4992570579f
};

__constant__ float c_loss_erb_tilt[24] = {
    -0.9958362363f, -0.7184494780f, -0.5541309880f, -0.4203061526f,
    -0.3037696647f, -0.1984727969f, -0.1012845592f, -0.0104359646f,
     0.0751526874f,  0.1571991664f,  0.2365197213f,  0.3134654788f,
     0.3881591477f,  0.4606239913f,  0.5312576200f,  0.6005537611f,
     0.6686739429f,  0.7358529207f,  0.8023116581f,  0.8680386083f,
     0.9330615707f,  0.9976723132f,  1.0000000000f,  1.0000000000f
};

__constant__ float c_loss_short_w[9] = {
    0.0673076923f, 0.0817307692f, 0.0961538462f,
    0.1105769231f, 0.1250000000f, 0.1394230769f,
    0.1442307692f, 0.1298076923f, 0.1057692308f
};

static constexpr int LOSS_ERB_PRES_B0 = 12; // matches masks.rs: 1500..4500 Hz (6 bands)
static constexpr int LOSS_ERB_PRES_B1 = 18;
static constexpr int LOSS_ERB_HF_B0   = 18; // matches masks.rs: >= 4800 Hz (6 bands)
static constexpr float LOSS_ERB_SUBBAND_INV = 1.0f / 6.0f;

__device__ __forceinline__ float loss_rms_to_db_norm(float r) {
    float db = 20.0f * log10f(fmaxf(r, 1e-4f));
    db = fminf(fmaxf(db, -42.0f), 3.0f);
    return (db + 42.0f) * (1.0f / 45.0f);
}

extern "C" __global__ void resid_fp_eval_loss_batch(
    const GpuAudioFeatures* __restrict__ cand_feats,
    const GpuAudioFeatures* __restrict__ ref_feats,
    const GpuAudioFeatures* const* __restrict__ ref_ptrs,
    const PatchLossJobGpu* __restrict__ jobs,
    float* __restrict__ out_note_losses,
    float* __restrict__ out_note_weights,
    float* __restrict__ out_note_fine_am,
    int32_t n_jobs
) {
    const int32_t j = (int32_t)(blockIdx.x * blockDim.x + threadIdx.x);
    if (j >= n_jobs) return;

    const PatchLossJobGpu job = jobs[j];
    const uint32_t ref_group = job.ref_idx >> 16;
    const uint32_t ref_local = job.ref_idx & 0xFFFFu;
    const GpuAudioFeatures* __restrict__ rf = ref_ptrs
        ? (ref_ptrs[ref_group] + ref_local)
        : &ref_feats[ref_local];
    const GpuAudioFeatures* __restrict__ cf = &cand_feats[job.feat_idx];

    const int32_t r_nf = rf->n_frames;
    const int32_t c_nf = cf->n_frames;
    const int32_t nf = (r_nf < c_nf) ? r_nf : c_nf;
    if (nf < 2) {
        out_note_losses[j] = 0.0f;
        out_note_weights[j] = 0.0f;
        out_note_fine_am[j] = 0.0f;
        return;
    }

    const int32_t r_gf = rf->gate_frames;
    const float dur_weight = sqrtf(fminf(fmaxf((float)r_gf / 25.0f, 0.4f), 3.0f));
    const float tick_ms = 20.0f / (float)((job.multispeed >= 1u) ? job.multispeed : 1u);
    const bool inc_fine_am = (job.flags & 0x01u) != 0u;
    const bool fast_f1_loss = (job.flags & 0x02u) != 0u;

    // 0. Headroom & ADSR Gate Lag
    const float env_starv = fmaxf(logf(0.98f / fmaxf(cf->env_peak, 1e-3f)), 0.0f);
    const float cand_att_ms = c_loss_att_ms[(job.genome_ad >> 4) & 0x0Fu];
    const float raw_gate_ms = fmaxf((float)r_gf * 20.0f, 30.0f);
    const float gt_cut_ms = ((job.genome_gatetimer & 0x40u) != 0u)
        ? 0.0f
        : fminf((float)(job.genome_gatetimer & 0x3Fu) * tick_ms, 35.0f);
    const float eff_gate_ms = fmaxf(raw_gate_ms - gt_cut_ms, 25.0f);
    const float att_lag_ex = fmaxf((cand_att_ms / eff_gate_ms) - 0.30f, 0.0f);
    const float att_lag_w = 4.5f;
    const float peak_deficit = fmaxf(logf(0.25f / fmaxf(cf->raw_peak, 1e-4f)), 0.0f);
    const float peak_ceil = fmaxf(rf->raw_peak, 1.65f);
    const float peak_excess = fmaxf(cf->raw_peak - peak_ceil, 0.0f);

    const float sust_rms_scale = fminf(fmaxf(rf->sust_late_rms / 0.35f, 0.0f), 1.0f);
    const float sid_mix_rms_floor = 0.24f * sust_rms_scale;
    const float target_rms = fmaxf(rf->raw_rms, sid_mix_rms_floor) * fminf(fmaxf(job.vel_dyn, 0.20f), 1.0f);
    const float rms_deficit = fmaxf(logf(target_rms / fmaxf(cf->raw_rms, 1e-4f)), 0.0f);
    const float headroom_loss = 3.0f * env_starv * env_starv
        + att_lag_w * att_lag_ex * att_lag_ex
        + 0.5f * peak_deficit * peak_deficit
        + 3.0f * peak_excess * peak_excess
        + (1.2f * sust_rms_scale) * rms_deficit * rms_deficit;

    // 1. Multi-Resolution ADSR Envelope Trajectory + Post-Gate Release Envelope
    float env_sum = 0.0f, db_l1_sum = 0.0f, db_l2_sum = 0.0f;
    float tail_cut_sum = 0.0f, tail_cut_w = 0.0f;
    const int32_t tail_start = ((r_gf / 4) > 2) ? (r_gf / 4) : 2;
    const int32_t rel_s = (r_gf < nf) ? r_gf : nf;

    float rel_rms_sum = 0.0f, rel_db_sum = 0.0f, rel_drop_def_sum = 0.0f, rel_slope_err_sum = 0.0f;
    int32_t rel_drop_cnt = 0;
    float prev_rlin = 0.0f, prev_clin = 0.0f, prev_rdb = 0.0f, prev_cdb = 0.0f;

    for (int32_t i = 0; i < nf; ++i) {
        const float rlin = __ldg(&rf->rms[i]);
        const float clin = __ldg(&cf->rms[i]);
        const float rdb = loss_rms_to_db_norm(rlin);
        const float cdb = loss_rms_to_db_norm(clin);
        const float d = rlin - clin;
        env_sum += d * d;
        const float dd = rdb - cdb;
        db_l1_sum += fabsf(dd);
        db_l2_sum += dd * dd;
        if (i >= tail_start && rdb > 0.0f) {
            const float w = rdb * rdb;
            const float def = fmaxf(rdb - cdb, 0.0f);
            tail_cut_sum += w * def * def;
            tail_cut_w += w;
        }
        if (i >= rel_s) {
            rel_rms_sum += d * d;
            rel_db_sum += dd * dd;
            if (rlin >= 0.06f) {
                const float def = fmaxf(rdb - cdb, 0.0f);
                rel_drop_def_sum += def * def;
                rel_drop_cnt++;
            }
            if (i > rel_s) {
                const float r_sl_db = rdb - prev_rdb;
                const float c_sl_db = cdb - prev_cdb;
                const float r_sl_lin = rlin - prev_rlin;
                const float c_sl_lin = clin - prev_clin;
                rel_slope_err_sum += fabsf(r_sl_db - c_sl_db) + fabsf(r_sl_lin - c_sl_lin);
            }
            prev_rlin = rlin;
            prev_clin = clin;
            prev_rdb = rdb;
            prev_cdb = cdb;
        }
    }
    const float inv_nf = 1.0f / (float)nf;
    const float env_loss = env_sum * inv_nf;
    const float tail_cut_loss = (tail_cut_w > 1e-6f) ? (tail_cut_sum / tail_cut_w) : 0.0f;
    const float env_db_loss = 0.5f * (db_l1_sum * inv_nf) + (db_l2_sum * inv_nf) + 0.8f * tail_cut_loss;
    const float sust_late_def = fmaxf(rf->sust_late_rms - cf->sust_late_rms, 0.0f);
    const float tail_collapse_loss = 4.0f * tail_cut_loss
        + 12.0f * tail_cut_loss * tail_cut_loss
        + 3.2f * sust_late_def * sust_late_def;

    float rel_env_loss = 0.0f;
    if (nf > rel_s + 1) {
        const float rel_len = (float)(nf - rel_s);
        const float rel_rms_mse = rel_rms_sum / rel_len;
        const float rel_db_mse = rel_db_sum / rel_len;
        const float rel_drop_mse = (rel_drop_cnt > 0) ? (rel_drop_def_sum / (float)rel_drop_cnt) : 0.0f;
        const float rel_slope_err = rel_slope_err_sum / (float)(nf - rel_s - 1);
        rel_env_loss = rel_rms_mse + 1.2f * rel_db_mse + 1.8f * rel_drop_mse + 1.5f * rel_slope_err;
    }

    const int32_t ns_fine = (rf->n_eframes < cf->n_eframes) ? rf->n_eframes : cf->n_eframes;
    const int32_t ns_punch = (ns_fine < 12) ? ns_fine : 12;
    float onset_sum = 0.0f, punch_sum = 0.0f;
    for (int32_t i = 0; i < ns_fine; ++i) {
        const float d = __ldg(&rf->onset_rms_fine[i]) - __ldg(&cf->onset_rms_fine[i]);
        const float d2 = d * d;
        onset_sum += d2;
        if (i < ns_punch) punch_sum += d2;
    }
    const float onset_env_loss = (ns_fine > 0) ? (onset_sum / (float)ns_fine) : 0.0f;
    const float onset_punch_loss = (ns_punch > 0) ? (punch_sum / (float)ns_punch) : 0.0f;

    const float rise_log_diff = log2f((cf->onset_rise_ms + 4.0f) / (rf->onset_rise_ms + 4.0f));
    const float att_timing_loss = (rise_log_diff / 1.2f) * (rise_log_diff / 1.2f);

    const int32_t c_gf = cf->gate_frames;
    int32_t ref_t50 = r_gf, ref_t90 = r_gf;
    const int32_t r_t_end = (r_gf < r_nf) ? r_gf : r_nf;
    for (int32_t t = 0; t < r_t_end; ++t) {
        const float v = __ldg(&rf->rms[t]);
        if (ref_t50 == r_gf && v >= 0.50f) ref_t50 = t;
        if (v >= 0.90f) { ref_t90 = t; break; }
    }
    int32_t cand_t50 = c_gf, cand_t90 = c_gf;
    const int32_t c_t_end = (c_gf < c_nf) ? c_gf : c_nf;
    for (int32_t t = 0; t < c_t_end; ++t) {
        const float v = __ldg(&cf->rms[t]);
        if (cand_t50 == c_gf && v >= 0.50f) cand_t50 = t;
        if (v >= 0.90f) { cand_t90 = t; break; }
    }
    const float d_t50 = log2f(((float)cand_t50 + 3.0f) / ((float)ref_t50 + 3.0f)) / 1.5f;
    const float d_t90 = log2f(((float)cand_t90 + 3.0f) / ((float)ref_t90 + 3.0f)) / 1.5f;
    const float env_ramp_loss = 0.16f * d_t50 * d_t50 + 0.18f * d_t90 * d_t90;

    const float d_se_r = rf->sust_early_rms - cf->sust_early_rms;
    const float d_sl_r = rf->sust_late_rms - cf->sust_late_rms;
    const float d_rl_r = rf->rel_rms - cf->rel_rms;
    const float d_rll_r = rf->rel_late_rms - cf->rel_late_rms;
    const float decay_drop_loss = 0.45f * (d_se_r * d_se_r + d_sl_r * d_sl_r)
        + 0.25f * (d_rl_r * d_rl_r)
        + 0.45f * (d_rll_r * d_rll_r);

    float rel_def_loss = 0.0f;
    if (rf->rel_rms > 0.08f) {
        const float d = fmaxf(rf->rel_rms - cf->rel_rms - 0.04f, 0.0f) / 0.25f;
        rel_def_loss = 0.35f * d * d;
    }

    const int32_t n_ed = (rf->early_decay_len < cf->early_decay_len) ? rf->early_decay_len : cf->early_decay_len;
    float early_decay_loss = 0.0f;
    if (n_ed >= 2) {
        float l1_sum = 0.0f, slope_sum = 0.0f;
        float prev_r = 0.0f, prev_c = 0.0f;
        for (int32_t k = 0; k < n_ed; ++k) {
            const float rv = __ldg(&rf->early_decay_curve[k]);
            const float cv = __ldg(&cf->early_decay_curve[k]);
            l1_sum += fabsf(rv - cv);
            if (k > 0) {
                slope_sum += fabsf((rv - prev_r) - (cv - prev_c));
            }
            prev_r = rv;
            prev_c = cv;
        }
        early_decay_loss = (l1_sum / (float)n_ed) + 1.5f * (slope_sum / (float)(n_ed - 1));
    }

    // 2. MR-STFT Onset Spectrogram & Click/Flux Continuity
    float onset_mr_loss = 0.0f;
    float onset_click_loss = 0.0f;
    if (!fast_f1_loss) {
        const int32_t ns_spec = (rf->n_sframes < cf->n_sframes) ? rf->n_sframes : cf->n_sframes;
        if (ns_spec > 0) {
            float mr_sum = 0.0f;
            for (int32_t f = 0; f < ns_spec; ++f) {
                const int32_t off = f * 9;
                for (int32_t b = 0; b < 9; ++b) {
                    const float d = __ldg(&rf->onset_spec_fine[off + b]) - __ldg(&cf->onset_spec_fine[off + b]);
                    mr_sum += d * d * c_loss_short_w[b];
                }
            }
            onset_mr_loss = mr_sum / (float)ns_spec;
        }

        const int32_t r_fl = (rf->n_sframes > 1) ? (rf->n_sframes - 1) : 0;
        const int32_t c_fl = (cf->n_sframes > 1) ? (cf->n_sframes - 1) : 0;
        const int32_t nf_flux = (r_fl < c_fl) ? r_fl : c_fl;
        float flux_ex_sum = 0.0f, flux_peak_aligned_ex = 0.0f;
        for (int32_t f = 0; f < nf_flux; ++f) {
            const float ex = fmaxf(__ldg(&cf->onset_flux_seq[f]) - __ldg(&rf->onset_flux_seq[f]) * 1.15f - 0.010f, 0.0f);
            flux_ex_sum += ex * ex;
            if (ex > flux_peak_aligned_ex) flux_peak_aligned_ex = ex;
        }
        const float flux_ex_mean = (nf_flux > 0) ? (flux_ex_sum / (float)nf_flux) : 0.0f;
        const float post_flux_rms_ex = fmaxf(cf->onset_post_flux_rms - rf->onset_post_flux_rms * 1.15f - 0.008f, 0.0f);
        const float post_flux_peak_ex = fmaxf(cf->onset_post_flux_peak - rf->onset_post_flux_peak * 1.15f - 0.018f, 0.0f);
        onset_click_loss = 10.0f * flux_ex_mean
            + 14.0f * flux_peak_aligned_ex * flux_peak_aligned_ex
            + 18.0f * post_flux_rms_ex * post_flux_rms_ex
            + 12.0f * post_flux_peak_ex * post_flux_peak_ex;
    }

    const int32_t r_rise_cap = ((rf->rise_frame + 3) > 4) ? (rf->rise_frame + 3) : 4;
    int32_t a_len = (rf->att_slice_len < cf->att_slice_len) ? rf->att_slice_len : cf->att_slice_len;
    if (r_rise_cap < a_len) a_len = r_rise_cap;
    float att_seq_loss = 0.0f;
    if (a_len > 0) {
        float att_seq_sum = 0.0f;
        for (int32_t f = 0; f < a_len; ++f) {
            const int32_t off = f * 24;
            for (int32_t b = 0; b < 24; ++b) {
                const float d = __ldg(&rf->att_erb_seq[off + b]) - __ldg(&cf->att_erb_seq[off + b]);
                att_seq_sum += d * d * c_loss_erb_w[b];
            }
        }
        att_seq_loss = att_seq_sum / (float)a_len;
    }

    // Early pitch deviation penalty
    float early_pitch_loss = 0.0f;
    if (!fast_f1_loss && rf->tonal_strength >= 0.35f && rf->p95_pitch_dev_cents < 40.0f) {
        const float ex = fmaxf(cf->early_pitch_dev_st - rf->early_pitch_dev_st - 0.65f, 0.0f);
        early_pitch_loss = 1.8f * ex + 2.5f * ex * ex;
    }

    // 3. Harmonic Partials H1..H16 & Fine 48-band Sustain Ceiling
    float early_h_sum = 0.0f, sust_h_sum = 0.0f, rel_h_sum = 0.0f;
    float sust_h_invented_max = 0.0f, sust_h_deficit_max = 0.0f, low_h14_sum = 0.0f;
    float low_h_slope_sq_sum = 0.0f, prev_ref_h = 0.0f, prev_cand_h = 0.0f;
    for (int32_t i = 0; i < 16; ++i) {
        const float reh = __ldg(&rf->early_harm[i]);
        const float ceh = __ldg(&cf->early_harm[i]);
        const float rse = __ldg(&rf->sust_harm_early[i]);
        const float cse = __ldg(&cf->sust_harm_early[i]);
        const float rsl = __ldg(&rf->sust_harm_late[i]);
        const float csl = __ldg(&cf->sust_harm_late[i]);
        const float rsf = __ldg(&rf->sust_harm_flicker[i]);
        const float csf = __ldg(&cf->sust_harm_flicker[i]);
        const float rrh = __ldg(&rf->rel_harm[i]);
        const float crh = __ldg(&cf->rel_harm[i]);

        const float de = reh - ceh;
        early_h_sum += de * de;
        const float dse = rse - cse;
        const float dsl = rsl - csl;
        const float dsf = rsf - csf;
        sust_h_sum += 0.45f * dse * dse + 0.55f * dsl * dsl + dsf * dsf;
        const float ref_h = 0.45f * rse + 0.55f * rsl;
        const float cand_h = 0.45f * cse + 0.55f * csl;
        if (ref_h > 0.20f) {
            const float def_h = fmaxf(ref_h - cand_h - 0.10f, 0.0f);
            if (def_h > sust_h_deficit_max) sust_h_deficit_max = def_h;
        }
        if (i >= 1 && i < 6) {
            const float d_slope = (prev_ref_h - ref_h) - (prev_cand_h - cand_h);
            low_h_slope_sq_sum += d_slope * d_slope;
        }
        prev_ref_h = ref_h;
        prev_cand_h = cand_h;
        if (i >= 1) {
            const float ex_h = fmaxf(0.45f * (cse - rse) + 0.55f * (csl - rsl) - 0.08f, 0.0f);
            if (ex_h > sust_h_invented_max) sust_h_invented_max = ex_h;
        }
        const float dr = rrh - crh;
        rel_h_sum += dr * dr;
        if (i < 4) {
            low_h14_sum += 0.25f * de * de + 0.35f * dse * dse + 0.40f * dsl * dsl;
        }
    }
    const float early_h_loss = early_h_sum * (1.0f / 16.0f);
    const float sust_h_loss = sust_h_sum * (1.0f / 16.0f);
    const float rel_h_loss = rel_h_sum * (1.0f / 16.0f);
    const float low_h14_loss = low_h14_sum * 0.25f;
    const float low_h_slope_loss = low_h_slope_sq_sum * (1.0f / 5.0f);

    float sust_fine_excess_max = 0.0f;
    float sust_fine_excess_sq_sum = 0.0f;
    float sust_fine_deficit_sq_sum = 0.0f;
    float sust_fine_prom_max = 0.0f;
    float sust_fine_prom_sq_sum = 0.0f;
    for (int32_t b = 0; b < 48; ++b) {
        const float rf_s = __ldg(&rf->sust_fine_spec[b]);
        const float cf_s = __ldg(&cf->sust_fine_spec[b]);
        const float ex_f = fmaxf((cf_s - rf_s) - 0.10f, 0.0f);
        if (ex_f > sust_fine_excess_max) sust_fine_excess_max = ex_f;
        sust_fine_excess_sq_sum += ex_f * ex_f;
        if (rf_s > 0.25f) {
            const float def_f = fmaxf(rf_s - cf_s - 0.12f, 0.0f);
            sust_fine_deficit_sq_sum += def_f * def_f;
        }
        if (b >= 1 && b < 47) {
            const float r_base = 0.5f * (__ldg(&rf->sust_fine_spec[b - 1]) + __ldg(&rf->sust_fine_spec[b + 1]));
            const float c_base = 0.5f * (__ldg(&cf->sust_fine_spec[b - 1]) + __ldg(&cf->sust_fine_spec[b + 1]));
            const float r_prom = fmaxf(rf_s - r_base, 0.0f);
            const float c_prom = fmaxf(cf_s - c_base, 0.0f);
            const float aud_w = fminf(fmaxf((cf_s - 0.25f) * (1.0f / 0.35f), 0.0f), 1.0f);
            const float prom_ex = fmaxf(c_prom - r_prom - 0.06f, 0.0f) * aud_w;
            if (prom_ex > sust_fine_prom_max) sust_fine_prom_max = prom_ex;
            sust_fine_prom_sq_sum += prom_ex * prom_ex;
        }
    }
    const float sust_fine_excess_mean_sq = sust_fine_excess_sq_sum * (1.0f / 48.0f);
    const float sust_fine_deficit_mean_sq = sust_fine_deficit_sq_sum * (1.0f / 48.0f);
    const float sust_fine_prom_mean_sq = sust_fine_prom_sq_sum * (1.0f / 46.0f);

    // 4. Time-Evolving 24-Band ERB Spectrum
    const float brightness = job.brightness;
    const float b_clamp = fminf(fmaxf(brightness, -1.0f), 1.0f) * 0.10f;
    const bool use_tilt = (brightness != 0.0f);
    float sust_erb_early_loss = 0.0f, sust_erb_late_loss = 0.0f;
    float rel_erb_loss = 0.0f, att_erb_loss = 0.0f;
    float max_w_abs = 0.0f, sust_invented_max = 0.0f;
    float pres_sum = 0.0f, pres_miss_sum = 0.0f, pres_miss_max = 0.0f, att_pres_sum = 0.0f;
    float sust_hf_sum = 0.0f, sust_hf_max = 0.0f, att_hf_sum = 0.0f;
    float sust_hf_miss_sum = 0.0f, sust_hf_miss_max = 0.0f, att_hf_miss_sum = 0.0f;

    for (int32_t b = 0; b < 24; ++b) {
        const float shift = use_tilt ? (b_clamp * c_loss_erb_tilt[b]) : 0.0f;
        const float w_b = c_loss_erb_w[b];
        const float ref_se = fminf(fmaxf(__ldg(&rf->sust_erb_early[b]) + shift, 0.0f), 1.0f);
        const float ref_sl = fminf(fmaxf(__ldg(&rf->sust_erb_late[b]) + shift, 0.0f), 1.0f);
        const float ref_r  = fminf(fmaxf(__ldg(&rf->rel_erb[b]) + shift, 0.0f), 1.0f);
        const float ref_a  = fminf(fmaxf(__ldg(&rf->att_erb[b]) + shift, 0.0f), 1.0f);

        const float cand_se = __ldg(&cf->sust_erb_early[b]);
        const float cand_sl = __ldg(&cf->sust_erb_late[b]);
        const float cand_r  = __ldg(&cf->rel_erb[b]);
        const float cand_a  = __ldg(&cf->att_erb[b]);

        const float sd_e = cand_se - ref_se;
        const float sd_l = cand_sl - ref_sl;
        const float sd = 0.45f * sd_e + 0.55f * sd_l;
        const float rd = cand_r - ref_r;
        const float ad = cand_a - ref_a;

        sust_erb_early_loss += sd_e * sd_e * w_b;
        sust_erb_late_loss  += sd_l * sd_l * w_b;
        rel_erb_loss += rd * rd * w_b;
        att_erb_loss += ad * ad * w_b;

        const float w_abs = fabsf(sd) * sqrtf(c_loss_erb_pk_w[b]);
        if (w_abs > max_w_abs) max_w_abs = w_abs;
        const float inv_ex = fmaxf(sd - 0.04f, 0.0f);
        if (inv_ex > sust_invented_max) sust_invented_max = inv_ex;

        if (b >= LOSS_ERB_PRES_B0 && b < LOSS_ERB_PRES_B1) { // presence_mask (1500..4500 Hz, 6 bands)
            pres_sum += 0.45f * sd_e * sd_e + 0.55f * sd_l * sd_l;
            att_pres_sum += ad * ad;
            const float miss_e = fmaxf(-sd_e, 0.0f);
            const float miss_l = fmaxf(-sd_l, 0.0f);
            const float s_miss = fmaxf(miss_l, miss_e * 0.85f);
            pres_miss_sum += 0.45f * miss_e * miss_e + 0.55f * miss_l * miss_l;
            if (s_miss > pres_miss_max) pres_miss_max = s_miss;
        }
        if (b >= LOSS_ERB_HF_B0) { // hf_mask (>= 4800 Hz, 6 bands)
            const float sde_pos = fmaxf(sd_e, 0.0f);
            const float sdl_pos = fmaxf(sd_l, 0.0f);
            const float s_ex = fmaxf(sdl_pos, sde_pos * 0.85f);
            const float a_ex = fmaxf(ad, 0.0f);
            sust_hf_sum += 0.45f * sde_pos * sde_pos + 0.55f * sdl_pos * sdl_pos;
            if (s_ex > sust_hf_max) sust_hf_max = s_ex;
            att_hf_sum += a_ex * a_ex;

            const float miss_e = fmaxf(-sd_e, 0.0f);
            const float miss_l = fmaxf(-sd_l, 0.0f);
            const float miss_a = fmaxf(-ad, 0.0f);
            const float s_miss = fmaxf(miss_l, miss_e * 0.85f);
            sust_hf_miss_sum += 0.45f * miss_e * miss_e + 0.55f * miss_l * miss_l;
            if (s_miss > sust_hf_miss_max) sust_hf_miss_max = s_miss;
            att_hf_miss_sum += miss_a * miss_a;
        }
    }
    const float sust_erb_loss = 0.45f * sust_erb_early_loss + 0.55f * sust_erb_late_loss;
    const float erb_max_dev_loss = max_w_abs * max_w_abs;
    const float presence_erb_loss = (pres_sum + 0.55f * att_pres_sum) * LOSS_ERB_SUBBAND_INV;
    const float presence_missing_loss = (pres_miss_sum * LOSS_ERB_SUBBAND_INV)
        + 0.40f * pres_miss_max * pres_miss_max;
    const float hf_harsh_loss = (sust_hf_sum * LOSS_ERB_SUBBAND_INV)
        + 0.50f * sust_hf_max * sust_hf_max
        + 0.65f * (att_hf_sum * LOSS_ERB_SUBBAND_INV);
    const float hf_missing_loss = (sust_hf_miss_sum * LOSS_ERB_SUBBAND_INV)
        + 0.50f * sust_hf_miss_max * sust_hf_miss_max
        + 0.40f * (att_hf_miss_sum * LOSS_ERB_SUBBAND_INV);

    const float rel_hang_ex = fmaxf(cf->rel_late_rms - rf->rel_late_rms - 0.05f, 0.0f);
    const float sust_hang_ex = fmaxf(cf->sust_late_rms - rf->sust_late_rms - 0.08f, 0.0f);
    const float hang_loss = 0.65f * rel_hang_ex * rel_hang_ex + 0.45f * sust_hang_ex * sust_hang_ex;

    // 5. Roughness, AM-Flutter, Tick-Flux, Impurity, Flatness/Crest/ACF, Vibrato, Chroma
    const float spec_rough_diff = fmaxf(cf->spec_roughness - rf->spec_roughness * 1.12f - 0.012f, 0.0f);
    const float amp_rough_diff = fmaxf(cf->amp_roughness - rf->amp_roughness * 1.12f - 0.008f, 0.0f);
    const float amp_rough_def = (rf->amp_roughness > 0.03f)
        ? fmaxf(rf->amp_roughness * 0.75f - cf->amp_roughness, 0.0f)
        : 0.0f;
    const float roughness_loss = 1.5f * spec_rough_diff
        + 16.0f * spec_rough_diff * spec_rough_diff
        + 1.5f * amp_rough_diff
        + 16.0f * amp_rough_diff * amp_rough_diff
        + 1.5f * amp_rough_def
        + 12.0f * amp_rough_def * amp_rough_def;

    const float am_fast_ex = fmaxf(cf->am_mod_fast - rf->am_mod_fast * 1.15f - 0.015f, 0.0f);
    const float am_fast_def = (rf->am_mod_fast > 0.04f)
        ? fmaxf(rf->am_mod_fast * 0.80f - cf->am_mod_fast, 0.0f)
        : 0.0f;
    const float am_fast_loss = 0.75f * am_fast_ex + 6.5f * am_fast_ex * am_fast_ex
        + 1.8f * am_fast_def + 10.0f * am_fast_def * am_fast_def;

    const float am_slow_ex = fmaxf(cf->am_mod_slow - rf->am_mod_slow * 1.15f - 0.015f, 0.0f);
    const float am_slow_def = fmaxf(rf->am_mod_slow * 0.80f - cf->am_mod_slow - 0.012f, 0.0f);
    const float am_slow_loss = 0.70f * am_slow_ex + 5.0f * am_slow_ex * am_slow_ex
        + 1.10f * am_slow_def + 7.5f * am_slow_def * am_slow_def;

    float tick_flux_loss = 0.0f;
    if (!fast_f1_loss) {
        const float tick_flux_ex = fmaxf(cf->tick_spec_flux - rf->tick_spec_flux * 1.15f - 0.04f, 0.0f);
        const float tick_flux_def = (rf->tick_spec_flux > 0.08f)
            ? fmaxf(rf->tick_spec_flux * 0.75f - cf->tick_spec_flux, 0.0f)
            : 0.0f;
        tick_flux_loss = 1.8f * tick_flux_ex + 5.5f * tick_flux_ex * tick_flux_ex
            + 1.6f * tick_flux_def + 6.0f * tick_flux_def * tick_flux_def;
    }

    const float sub_ex = fmaxf(cf->sub_rumble - rf->sub_rumble - 0.008f, 0.0f);
    const float inter_ex = fmaxf(cf->interharm_ratio - rf->interharm_ratio - 0.020f, 0.0f);
    const float inter_def = fmaxf(rf->interharm_ratio - cf->interharm_ratio - 0.025f, 0.0f);
    const float ipeak_ex = fmaxf(cf->interharm_peak - rf->interharm_peak - 0.06f, 0.0f);
    const float impurity_loss = 1.2f * sub_ex
        + 8.0f * sub_ex * sub_ex
        + 0.85f * inter_ex
        + 4.5f * inter_ex * inter_ex
        + 0.45f * inter_def
        + 2.0f * inter_def * inter_def
        + 0.65f * ipeak_ex
        + 2.4f * ipeak_ex * ipeak_ex;

    const float early_flat_ex = fmaxf(fabsf(cf->early_flatness - rf->early_flatness) - 0.08f, 0.0f);
    const float sust_flat_ex  = fmaxf(fabsf(cf->sust_flatness - rf->sust_flatness) - 0.08f, 0.0f);
    const float eb_ex = fmaxf(fabsf(cf->early_band_flatness - rf->early_band_flatness) - 0.04f, 0.0f);
    const float sb_ex = fmaxf(fabsf(cf->sust_band_flatness - rf->sust_band_flatness) - 0.04f, 0.0f);
    const float early_crest_ex = fmaxf(fabsf(cf->early_crest - rf->early_crest) - 0.10f, 0.0f);
    const float sust_crest_ex  = fmaxf(fabsf(cf->sust_crest - rf->sust_crest) - 0.10f, 0.0f);
    float acf_term = 0.0f;
    if (!fast_f1_loss) {
        const float early_acf_ex = fmaxf(fabsf(cf->early_acf - rf->early_acf) - 0.12f, 0.0f);
        const float sust_acf_ex  = fmaxf(fabsf(cf->sust_acf - rf->sust_acf) - 0.12f, 0.0f);
        const float tonal_w = fminf(fmaxf((rf->tonal_strength - 0.25f) / 0.45f, 0.0f), 1.0f);
        float tonal_early_acf_pen = 0.0f;
        if (rf->early_acf > 0.0f || cf->early_acf > 0.0f) {
            const float early_acf_def = fmaxf((rf->early_acf - cf->early_acf) - 0.14f, 0.0f);
            tonal_early_acf_pen = tonal_w * (1.2f * early_acf_def + 4.5f * early_acf_def * early_acf_def);
        }
        float tonal_sust_acf_pen = 0.0f;
        if (rf->sust_acf > 0.0f || cf->sust_acf > 0.0f) {
            const float sust_acf_def = fmaxf((rf->sust_acf - cf->sust_acf) - 0.14f, 0.0f);
            tonal_sust_acf_pen = tonal_w * (1.2f * sust_acf_def + 4.5f * sust_acf_def * sust_acf_def);
        }
        acf_term = 2.5f * (early_acf_ex * early_acf_ex + sust_acf_ex * sust_acf_ex)
            + 0.45f * (early_acf_ex + sust_acf_ex)
            + tonal_early_acf_pen
            + tonal_sust_acf_pen;
    }
    const float flatness_crest_loss = 2.8f * (early_flat_ex * early_flat_ex + sust_flat_ex * sust_flat_ex)
        + 0.25f * (early_flat_ex + sust_flat_ex)
        + 0.65f * (eb_ex + sb_ex)
        + 2.8f * (eb_ex * eb_ex + sb_ex * sb_ex)
        + 1.2f * (early_crest_ex * early_crest_ex + sust_crest_ex * sust_crest_ex)
        + acf_term;

    // 16x24 2D-ERB Structural Match (SpecDelta + Pearson 2D-Correlation + Sustain Band Excess)
    float erb_2d_loss = 0.0f;
    {
        float sum_x = 0.0f, sum_y = 0.0f, act_sq = 0.0f;
        int32_t act_cnt = 0;
        float sust_band_ex_max = 0.0f;
        for (int32_t b = 0; b < 24; ++b) {
            float ex_sum = 0.0f;
            for (int32_t t = 0; t < 16; ++t) {
                const int32_t idx_2d = t * 24 + b;
                const float x = __ldg(&rf->erb_grid_16x24[idx_2d]);
                const float y = __ldg(&cf->erb_grid_16x24[idx_2d]);
                sum_x += x;
                sum_y += y;
                if (x > 0.10f || y > 0.10f) {
                    const float d = y - x;
                    act_sq += d * d;
                    act_cnt++;
                }
                if (t >= 4) ex_sum += (y - x);
            }
            const float ex_mean = fmaxf(ex_sum * (1.0f / 12.0f) - 0.05f, 0.0f);
            if (ex_mean > sust_band_ex_max) sust_band_ex_max = ex_mean;
        }
        const float spec_delta = (act_cnt > 0) ? sqrtf(act_sq / (float)act_cnt) : 0.0f;
        const float mean_x = sum_x * (1.0f / 384.0f);
        const float mean_y = sum_y * (1.0f / 384.0f);
        float cov = 0.0f, var_x = 0.0f, var_y = 0.0f;
        for (int32_t i = 0; i < 384; ++i) {
            const float dx = __ldg(&rf->erb_grid_16x24[i]) - mean_x;
            const float dy = __ldg(&cf->erb_grid_16x24[i]) - mean_y;
            cov += dx * dy;
            var_x += dx * dx;
            var_y += dy * dy;
        }
        const float denom = sqrtf(var_x * var_y);
        const float corr_2d = (denom > 1e-9f) ? fminf(fmaxf(cov / denom, -1.0f), 1.0f) : 0.0f;
        const float corr_d = fminf(fmaxf(1.0f - corr_2d, 0.0f), 2.0f);
        erb_2d_loss = 0.28f * corr_d
            + 0.65f * corr_d * corr_d
            + 0.45f * spec_delta * spec_delta
            + 0.65f * sust_band_ex_max * sust_band_ex_max;
    }

    float vib_loss = 0.0f;
    if (!fast_f1_loss) {
        const bool vib_active = (rf->sust_vib_cents > 0.0f)
            || (cf->sust_vib_cents > 0.0f)
            || (rf->max_win_vib_cents > 0.0f)
            || (cf->max_win_vib_cents > 0.0f)
            || (rf->p95_pitch_dev_cents > 0.0f)
            || (cf->p95_pitch_dev_cents > 0.0f);
        if (vib_active) {
            const float bv = (rf->sust_vib_cents - cf->sust_vib_cents) / 18.0f;
            const float be = fmaxf(cf->sust_vib_cents - rf->sust_vib_cents - 3.0f, 0.0f) / 8.0f;
            const float we = fmaxf(cf->max_win_vib_cents - rf->max_win_vib_cents - 3.5f, 0.0f) / 8.0f;
            const float wd = (rf->max_win_vib_cents - cf->max_win_vib_cents) / 20.0f;
            const float le = fmaxf(cf->late_vib_cents - rf->late_vib_cents - 3.0f, 0.0f) / 8.0f;
            const float pe = fmaxf(cf->p95_pitch_dev_cents - rf->p95_pitch_dev_cents - 5.0f, 0.0f) / 12.0f;
            const float fe = fmaxf(cf->fast_vib_cents - rf->fast_vib_cents - 2.0f, 0.0f) / 6.0f;
            const float fs = (rf->fast_vib_cents - cf->fast_vib_cents) / 15.0f;
            float rate_match = 0.0f;
            if (rf->sust_vib_cents >= 6.0f) {
                if (cf->sust_vib_cents >= 6.0f) {
                    const float lr = log2f((cf->vib_rate_hz + 0.5f) / (rf->vib_rate_hz + 0.5f)) / 0.45f;
                    rate_match = lr * lr * 0.8f;
                } else {
                    const float mv = (rf->sust_vib_cents - cf->sust_vib_cents) / 10.0f;
                    rate_match = mv * mv * 0.8f;
                }
            }
            vib_loss = bv * bv + be * be * 1.5f + we * we * 1.5f + wd * wd * 0.5f
                + le * le * 1.4f + pe * pe * 1.4f + fe * fe * 2.5f + fs * fs * 0.3f + rate_match;
        }
    }

    float ref_chroma_norm2 = 0.0f, chroma_dot = 0.0f;
    for (int32_t i = 0; i < 12; ++i) {
        const float rc = __ldg(&rf->chroma_vec[i]);
        const float cc = __ldg(&cf->chroma_vec[i]);
        ref_chroma_norm2 += rc * rc;
        chroma_dot += rc * cc;
    }
    float chroma_loss = 0.0f;
    if (ref_chroma_norm2 > 0.25f) {
        const float chroma_dist = fminf(fmaxf(1.0f - chroma_dot, 0.0f), 1.0f);
        chroma_loss = 0.85f * chroma_dist + 1.15f * chroma_dist * chroma_dist;
    }

    // 6. Centroid
    const float sc_d = (rf->sust_centroid - cf->sust_centroid) / 1.8f;
    const float ac_d = (rf->att_centroid - cf->att_centroid) / 1.8f;
    const float cd_d = (rf->centroid_drop - cf->centroid_drop) / 1.5f;
    const float sust_c_loss = sc_d * sc_d;
    const float att_c_loss = ac_d * ac_d;
    const float c_drop_loss = cd_d * cd_d;

    // 7. Discontinuity / Anti-Click Penalties
    const float spike_ex          = fmaxf(cf->max_interior_spike - rf->max_interior_spike - 0.05f, 0.0f);
    const float step_max_ex       = fmaxf(cf->max_interior_step - rf->max_interior_step - 0.07f, 0.0f);
    const float step_mean_ex      = fmaxf(cf->mean_interior_step - rf->mean_interior_step - 0.03f, 0.0f);
    const float spec_jump_ex      = fmaxf(cf->max_interior_spec_jump - rf->max_interior_spec_jump - 0.05f, 0.0f);
    const float hf_erb_burst_ex   = fmaxf(cf->max_interior_hf_erb_burst - rf->max_interior_hf_erb_burst - 0.020f, 0.0f);
    const float full_erb_burst_ex = fmaxf(cf->max_interior_full_erb_burst - rf->max_interior_full_erb_burst - 0.025f, 0.0f);
    const float up_erb_jump_ex    = fmaxf(cf->max_interior_up_erb_jump - rf->max_interior_up_erb_jump - 0.04f, 0.0f);
    const float hf_burst_ex       = fmaxf(cf->max_interior_hf_burst - rf->max_interior_hf_burst - 0.12f, 0.0f);
    const float sample_click_ex   = fmaxf(cf->max_interior_sample_click - rf->max_interior_sample_click - 0.35f, 0.0f);
    const float dc_thump_ex       = fmaxf(cf->max_interior_dc_thump - rf->max_interior_dc_thump - 0.015f, 0.0f);
    const float dc_off_ex         = fmaxf(cf->max_dc_offset - rf->max_dc_offset - 0.12f, 0.0f);
    const float erb_notch_ex      = fmaxf(cf->max_interior_erb_notch - rf->max_interior_erb_notch - 0.025f, 0.0f);
    const float rms_dropout_ex    = fmaxf(cf->max_interior_rms_dropout - rf->max_interior_rms_dropout - 0.04f, 0.0f);
    const float hf_burst_scale    = fminf(fmaxf((rf->tonal_strength - 0.15f) / 0.20f, 0.0f), 1.0f);
    const float dropout_scale     = 0.35f + 0.65f * hf_burst_scale;
    const float smoothness_guard_loss = 1.2f * spike_ex
        + 0.8f * step_max_ex
        + 0.35f * step_mean_ex
        + 2.4f * spec_jump_ex
        + 3.0f * hf_erb_burst_ex
        + 3.2f * full_erb_burst_ex
        + 4.5f * up_erb_jump_ex
        + 8.0f * up_erb_jump_ex * up_erb_jump_ex
        + 4.5f * erb_notch_ex
        + 8.0f * erb_notch_ex * erb_notch_ex
        + (5.0f * rms_dropout_ex + 14.0f * rms_dropout_ex * rms_dropout_ex) * dropout_scale
        + (0.9f * hf_burst_ex + 0.45f * sample_click_ex) * hf_burst_scale
        + 8.0f * dc_thump_ex
        + 2.5f * dc_off_ex
        + 10.0f * dc_off_ex * dc_off_ex;

    float sample_loss = headroom_loss
        + 0.16f * env_loss
        + 0.24f * env_db_loss
        + tail_collapse_loss
        + 0.18f * early_decay_loss
        + 0.16f * onset_env_loss
        + 0.18f * onset_punch_loss
        + 0.07f * decay_drop_loss
        + rel_def_loss
        + 0.22f * rel_env_loss
        + hang_loss
        + 0.14f * att_timing_loss
        + env_ramp_loss
        + 0.11f * onset_mr_loss
        + 0.14f * att_seq_loss
        + 0.10f * onset_click_loss
        + job.static_pitch_loss
        + early_pitch_loss
        + chroma_loss
        + 0.05f * early_h_loss
        + 0.15f * sust_h_loss
        + 0.45f * sust_h_invented_max * sust_h_invented_max
        + 0.18f * sust_h_deficit_max * sust_h_deficit_max
        + 0.75f * sust_fine_excess_max * sust_fine_excess_max
        + 0.60f * sust_fine_excess_mean_sq
        + 0.25f * sust_fine_deficit_mean_sq
        + 1.50f * sust_fine_prom_max * sust_fine_prom_max
        + 1.20f * sust_fine_prom_mean_sq
        + 0.12f * low_h14_loss
        + 0.10f * low_h_slope_loss
        + 0.03f * rel_h_loss
        + 0.22f * sust_erb_loss
        + 0.05f * rel_erb_loss
        + 0.05f * att_erb_loss
        + 0.06f * erb_max_dev_loss
        + 0.65f * sust_invented_max * sust_invented_max
        + 0.22f * presence_erb_loss
        + 0.35f * presence_missing_loss
        + 0.40f * hf_harsh_loss
        + 0.40f * hf_missing_loss
        + roughness_loss
        + am_fast_loss
        + am_slow_loss
        + tick_flux_loss
        + impurity_loss
        + flatness_crest_loss
        + 0.22f * vib_loss
        + 0.14f * sust_c_loss
        + 0.10f * att_c_loss
        + 0.06f * c_drop_loss
        + smoothness_guard_loss
        + erb_2d_loss;

    float fine_am_pen = 0.0f;
    if (inc_fine_am) {
        if (rf->fine_am_ring > 0.06f) {
            const float def = fmaxf(rf->fine_am_ring * 0.78f - cf->fine_am_ring, 0.0f);
            fine_am_pen += 1.4f * def + 8.0f * def * def;
        }
        const float ex_lo  = fmaxf(cf->fine_am_rms_lo  - rf->fine_am_rms_lo  * 1.30f - 0.03f, 0.0f);
        const float ex_mid = fmaxf(cf->fine_am_rms_mid - rf->fine_am_rms_mid * 1.30f - 0.03f, 0.0f);
        const float ex_hi  = fmaxf(cf->fine_am_rms_hi  - rf->fine_am_rms_hi  * 1.30f - 0.03f, 0.0f);
        fine_am_pen += 0.8f * ex_lo + 5.0f * ex_lo * ex_lo;
        fine_am_pen += 0.8f * ex_mid + 5.0f * ex_mid * ex_mid;
        fine_am_pen += 0.8f * ex_hi + 5.0f * ex_hi * ex_hi;
        const float epk_lo  = fmaxf(cf->fine_am_pk_lo  - rf->fine_am_pk_lo  * 1.25f - 0.03f, 0.0f);
        const float epk_mid = fmaxf(cf->fine_am_pk_mid - rf->fine_am_pk_mid * 1.25f - 0.03f, 0.0f);
        const float epk_hi  = fmaxf(cf->fine_am_pk_hi  - rf->fine_am_pk_hi  * 1.25f - 0.03f, 0.0f);
        fine_am_pen += 2.0f * epk_lo + 12.0f * epk_lo * epk_lo;
        fine_am_pen += 2.0f * epk_mid + 12.0f * epk_mid * epk_mid;
        fine_am_pen += 2.0f * epk_hi + 12.0f * epk_hi * epk_hi;
    }

    out_note_losses[j] = sample_loss * dur_weight;
    out_note_weights[j] = dur_weight;
    out_note_fine_am[j] = fine_am_pen * dur_weight;
}

// ============================================================================
// Phase 3B / 5B: Linear-STFT Bank Extraction, STFT Mix Loss & 8580 Analytic Filter Grid
// ============================================================================

extern "C" __global__ __launch_bounds__(256, 2) void resid_fp_extract_stft_batch(
    const float* __restrict__ samples_in,      // [batch_size * sample_note_stride]
    const FeatureMasksGpu* __restrict__ masks_arr,
    const int32_t* __restrict__ mask_indices,  // [batch_size] or nullptr (use 0)
    float2* __restrict__ out_stft,             // [batch_size * max_frames * stft_bins_stride]
    float* __restrict__ out_rms_env,           // [batch_size * max_frames]
    float* __restrict__ out_raw_stats,         // [batch_size * 2]: {raw_rms, raw_peak}
    int32_t batch_size,
    int32_t n_out_samples,
    int32_t sample_note_stride,
    int32_t max_frames,
    int32_t stft_bins_stride
) {
    const int note_idx = (int)blockIdx.x;
    if (note_idx >= batch_size) return;

    const int tid = (int)threadIdx.x;
    const int bdim = (int)blockDim.x;
    const int mask_idx = (mask_indices != nullptr) ? mask_indices[note_idx] : 0;
    const FeatureMasksGpu* __restrict__ m = &masks_arr[mask_idx];

    const float* __restrict__ wav = samples_in + (size_t)note_idx * (size_t)sample_note_stride;
    const int wav_len = n_out_samples;
    const int hop = m->hop;
    const int win_len = m->win_len;
    const int n_bins = m->n_bins;
    const int m_main = m->m_main;

    int n_frames = (wav_len >= win_len) ? ((wav_len - win_len) / hop + 1) : 1;
    if (n_frames > max_frames) n_frames = max_frames;

    __shared__ float2 s_fft[RESID_FEAT_MAX_M_MAIN];
    __shared__ float  s_red[256];

    // 1. raw_rms, raw_peak
    float l_sq = 0.0f, l_pk = 0.0f;
    for (int i = tid; i < wav_len; i += bdim) {
        const float v = __ldg(&wav[i]);
        l_sq += v * v;
        const float av = fabsf(v);
        if (av > l_pk) l_pk = av;
    }
    const float tot_sq = block_reduce_sum(l_sq, s_red, tid, bdim);
    const float raw_pk = block_reduce_max(l_pk, s_red, tid, bdim);
    if (tid == 0) {
        out_raw_stats[note_idx * 2 + 0] = (wav_len > 0) ? sqrtf(tot_sq / (float)wav_len) : 0.0f;
        out_raw_stats[note_idx * 2 + 1] = raw_pk;
    }

    // 2. Unwindowed frame RMS (1 warp per frame)
    float* dst_rms = out_rms_env + (size_t)note_idx * (size_t)max_frames;
    {
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        for (int f = warp; f < n_frames; f += n_warps) {
            const int s0 = f * hop;
            float f_sq = 0.0f;
            for (int i = lane; i < win_len; i += 32) {
                const int idx = s0 + i;
                const float v = (idx < wav_len) ? __ldg(&wav[idx]) : 0.0f;
                f_sq += v * v;
            }
            const float sum_sq = warp_reduce_sum(f_sq);
            if (lane == 0) {
                dst_rms[f] = sqrtf(sum_sq / (float)win_len + 1e-8f);
            }
        }
        for (int f = n_frames + tid; f < max_frames; f += bdim) {
            dst_rms[f] = 0.0f;
        }
    }

    // 3. Zero-padded Pow2 Radix-4 STFT -> complex float2 spectra
    float2* dst_stft = out_stft + ((size_t)note_idx * (size_t)max_frames) * (size_t)stft_bins_stride;
    for (int f_pair = 0; f_pair < n_frames; f_pair += 2) {
        const int f0_idx = f_pair;
        const int f1_idx = f_pair + 1;
        const bool has_f1 = (f1_idx < n_frames);
        const int s0_0 = f0_idx * hop;
        const int s0_1 = f1_idx * hop;

        for (int i = tid; i < m_main; i += bdim) {
            if (i < win_len) {
                const float w = __ldg(&m->window[i]);
                const float x0 = ((s0_0 + i < wav_len) ? __ldg(&wav[s0_0 + i]) : 0.0f) * w;
                const float x1 = (has_f1 && (s0_1 + i < wav_len)) ? (__ldg(&wav[s0_1 + i]) * w) : 0.0f;
                s_fft[i] = c_make(x0, x1);
            } else {
                s_fft[i] = c_make(0.0f, 0.0f);
            }
        }
        __syncthreads();

        smem_fft_radix2(s_fft, m_main, +1, tid, bdim);

        float2* out0 = dst_stft + (size_t)f0_idx * (size_t)stft_bins_stride;
        float2* out1 = dst_stft + (size_t)f1_idx * (size_t)stft_bins_stride;
        for (int k = tid; k < n_bins; k += bdim) {
            if (k == 0) {
                const float2 z = s_fft[0];
                out0[0] = c_make(z.x, 0.0f);
                if (has_f1) out1[0] = c_make(z.y, 0.0f);
            } else {
                const float2 a = s_fft[k];
                const float2 b = s_fft[m_main - k];
                out0[k] = c_make(0.5f * (a.x + b.x), 0.5f * (a.y - b.y));
                if (has_f1) out1[k] = c_make(0.5f * (a.y + b.y), 0.5f * (b.x - a.x));
            }
        }
        __syncthreads();
    }
}

struct StftEvalSmem {
    float   s_pow[RESID_FEAT_MAX_BINS];
    float   s_mean_pow[RESID_FEAT_MAX_BINS];
    float   s_early_pow[RESID_FEAT_MAX_BINS];
    float   s_rms_env[RESID_FEAT_MAX_FRAMES];
    float   s_norm_rms[RESID_FEAT_MAX_FRAMES];
    float   s_dc_ratio[RESID_FEAT_MAX_FRAMES];
    float   s_centroid_oct[RESID_FEAT_MAX_FRAMES];
    float   s_sub_ratio[RESID_FEAT_MAX_FRAMES];
    float   s_inter_ratio[RESID_FEAT_MAX_FRAMES];
    float   s_red[256];
    float   s_harm_att[16];
    float   s_harm_early[16];
    float   s_harm_sust_e[16];
    float   s_harm_sust_l[16];
    float   s_harm_sust_sum[16];
    float   s_harm_sust_sq[16];
    float   s_harm_rel[16];
    float   s_erb_att[24];
    float   s_erb_sust[24];
    float   s_erb_sust_e[24];
    float   s_erb_sust_l[24];
    float   s_erb_rel[24];
    float   s_erb_prev2[24];
    float   s_erb_prev1[24];
    float   s_erb_cur[24];
    float   s_erb_grid[16 * 24];
    float   s_chroma[12];
    float   s_fine[48];
    float   s_f[32];
    int32_t s_i[32];
    float   s_tmp_diffs[24];
    float   s_early_acf_wk;
    float   s_sust_acf_wk;
    float   s_max_dc_off;
    int32_t s_early_pow_cnt;
};

// Hann-window-compensated Wiener-Khinchin periodicity estimate from one-sided power spectrum pow_arr[0..m->n_bins].
// Skips DC bin 0 (exact zero-mean equivalence), projects onto 7 lags in [0.94..1.06] * T0 = sr / f0,
// and compensates for the normalized Hann window autocorrelation W_acf(tau / win_len).
__device__ __noinline__ float dev_wiener_khinchin_acf(
    const float* __restrict__ pow_arr,
    const FeatureMasksGpu* __restrict__ m,
    float* __restrict__ s_red,
    int tid,
    int bdim
) {
    const float f0_f32 = m->f0;
    const int n_bins = m->n_bins;
    const int m_main = m->m_main;
    const int win_len = m->win_len;
    if (f0_f32 < 40.0f || n_bins < 8 || m_main < 16 || win_len < 16) return 0.0f;
    const float t0 = (float)m->sr / f0_f32;
    const float inv_n = 1.0f / (float)m_main;
    const float inv_win = 1.0f / (float)win_len;
    const float two_pi = 6.2831853071795864769f;
    const int last_bin = n_bins - 1;

    float l_r0 = 0.0f;
    for (int b = 1 + tid; b < n_bins; b += bdim) {
        const float w = (b == last_bin) ? 1.0f : 2.0f;
        l_r0 += w * pow_arr[b];
    }
    const float r0 = block_reduce_sum(l_r0, s_red, tid, bdim);
    __syncthreads();
    if (r0 <= 1e-12f) return 0.0f;

    float best_acf = 0.0f;
    for (int li = 0; li < 7; ++li) {
        const float tau = t0 * (0.94f + 0.02f * (float)li);
        const float u_win = tau * inv_win;
        if (u_win >= 0.72f) continue;
        float su, cu;
        __sincosf(two_pi * u_win, &su, &cu);
        const float w_acf = (2.0f / 3.0f) * (1.0f - u_win) * (1.0f + 0.5f * cu) + su * (1.0f / two_pi);
        if (w_acf < 0.06f) continue;

        const float step_ang = two_pi * tau * inv_n;
        float l_rk = 0.0f;
        for (int b = 1 + tid; b < n_bins; b += bdim) {
            const float w = (b == last_bin) ? 1.0f : 2.0f;
            l_rk += w * pow_arr[b] * __cosf((float)b * step_ang);
        }
        const float rk = block_reduce_sum(l_rk, s_red, tid, bdim);
        __syncthreads();
        const float acf = rk / (r0 * w_acf);
        if (acf > best_acf) best_acf = acf;
    }
    return fminf(fmaxf(best_acf, 0.0f), 1.0f);
}

__device__ void stft_eval_init_schedule(
    StftEvalSmem& S,
    const FeatureMasksGpu* __restrict__ m,
    const GpuAudioFeatures* __restrict__ rf,
    int n_frames,
    float gate_sec,
    int tid,
    int bdim
) {
    for (int b = tid; b < m->n_bins; b += bdim) {
        S.s_mean_pow[b] = 0.0f;
        S.s_early_pow[b] = 0.0f;
    }
    if (tid < 16) {
        S.s_harm_att[tid] = 0.0f;
        S.s_harm_early[tid] = 0.0f;
        S.s_harm_sust_e[tid] = 0.0f;
        S.s_harm_sust_l[tid] = 0.0f;
        S.s_harm_sust_sum[tid] = 0.0f;
        S.s_harm_sust_sq[tid] = 0.0f;
        S.s_harm_rel[tid] = 0.0f;
    }
    if (tid < 24) {
        S.s_erb_att[tid] = 0.0f;
        S.s_erb_sust[tid] = 0.0f;
        S.s_erb_sust_e[tid] = 0.0f;
        S.s_erb_sust_l[tid] = 0.0f;
        S.s_erb_rel[tid] = 0.0f;
        S.s_erb_prev2[tid] = 0.0f;
        S.s_erb_prev1[tid] = 0.0f;
        S.s_erb_cur[tid] = 0.0f;
    }
    for (int idx = tid; idx < 16 * 24; idx += bdim) {
        S.s_erb_grid[idx] = 0.0f;
    }
    if (tid == 0) {
        float max_rms = 0.0f;
        for (int f = 0; f < n_frames; ++f) {
            if (S.s_rms_env[f] > max_rms) max_rms = S.s_rms_env[f];
        }
        float p95 = dev_percentile_active(S.s_rms_env, n_frames, 95, 100, 0.05f, S.s_mean_pow);
        p95 = fmaxf(fmaxf(p95, max_rms * 0.25f), 1e-6f);
        for (int f = 0; f < n_frames; ++f) {
            S.s_norm_rms[f] = S.s_rms_env[f] / (p95 + 1e-6f);
        }

        int gate_f = (gate_sec >= 0.0f)
            ? (int)llroundf(gate_sec * (float)RESID_PAL_FPS)
            : ((n_frames > 12) ? (n_frames - 12) : 4);
        if (n_frames > 4) {
            if (gate_f < 2) gate_f = 2;
            if (gate_f > n_frames - 2) gate_f = n_frames - 2;
        } else {
            if (gate_f < 1) gate_f = 1;
            if (gate_f > n_frames) gate_f = n_frames;
        }

        int rise_frame = -1;
        for (int f = 0; f < gate_f; ++f) {
            if (S.s_norm_rms[f] >= 0.80f) { rise_frame = f; break; }
        }
        if (rise_frame < 0) {
            for (int f = 0; f < n_frames; ++f) {
                if (S.s_norm_rms[f] >= 0.80f) { rise_frame = f; break; }
            }
        }
        if (rise_frame < 0) rise_frame = 1;

        int att_end = rise_frame + 1;
        if (att_end < 3) att_end = 3;
        if (att_end > gate_f) att_end = gate_f;
        if (att_end < 1) att_end = 1;

        int early_end = att_end + 6;
        if (early_end > gate_f) early_end = gate_f;
        if (early_end < att_end) early_end = att_end;

        int sust_start = 0;
        if (gate_f > 1) {
            sust_start = (early_end > 2) ? early_end : 2;
            if (sust_start > gate_f - 1) sust_start = gate_f - 1;
        }
        int sust_diff = (gate_f > sust_start) ? ((gate_f - sust_start) / 2) : 0;
        if (sust_diff < 1) sust_diff = 1;
        int sust_mid = sust_start + sust_diff;
        if (sust_mid > gate_f) sust_mid = gate_f;

        int rel_mid = (gate_f + 9 < n_frames) ? (gate_f + 9) : n_frames;
        int rel_end = (gate_f + 12 < n_frames) ? (gate_f + 12) : n_frames;

        const int32_t r_rise_cap = ((rf->rise_frame + 3) > 4) ? (rf->rise_frame + 3) : 4;
        int att_slice_len = att_end + 4;
        if (att_slice_len < 8) att_slice_len = 8;
        if (att_slice_len > n_frames) att_slice_len = n_frames;
        if (att_slice_len > RESID_FEAT_MAX_ATT_SLICE) att_slice_len = RESID_FEAT_MAX_ATT_SLICE;

        int a_len = (rf->att_slice_len < att_slice_len) ? rf->att_slice_len : att_slice_len;
        if (r_rise_cap < a_len) a_len = r_rise_cap;

        int last_aud_f = 0;
        for (int f = n_frames - 1; f >= 0; --f) {
            if (S.s_norm_rms[f] >= 0.04f) {
                last_aud_f = f + 1;
                break;
            }
        }

        S.s_i[0] = gate_f;
        S.s_i[1] = rise_frame;
        S.s_i[2] = att_end;
        S.s_i[3] = early_end;
        S.s_i[4] = sust_start;
        S.s_i[5] = sust_mid;
        S.s_i[6] = rel_mid;
        S.s_i[7] = rel_end;
        S.s_i[8] = a_len;
        S.s_i[9] = last_aud_f;
        S.s_i[10] = 0; // sust active cnt
        S.s_i[11] = 0; // early flat cnt
        int b_act_end = m->flat_b0;
        int b_min_hi = 0x7FFFFFFF;
        for (int b = m->flat_b0; b < m->flat_b1; ++b) {
            const float fr = m->freqs[b];
            if (fr <= 9500.0f) {
                b_act_end = b + 1;
                if (b_min_hi == 0x7FFFFFFF && fr >= 1200.0f) b_min_hi = b;
            }
        }
        if (b_act_end > m->flat_b0 + 1 && (b_min_hi == 0x7FFFFFFF || b_min_hi >= b_act_end)) {
            b_min_hi = b_act_end - 1;
        }

        S.s_i[12] = 0; // sust flat cnt
        S.s_i[13] = 0; // rough cnt
        S.s_i[14] = 0; // early_bf cnt
        S.s_i[15] = 0; // sust_bf cnt
        S.s_i[16] = b_act_end;
        S.s_i[17] = b_min_hi;
        S.s_i[18] = 0; // inter_peak_aud_cnt
        S.s_i[19] = 0; // inter_peak_sust_cnt
        S.s_f[10] = 0.0f; // early flat sum
        S.s_f[11] = 0.0f; // early crest sum
        S.s_f[12] = 0.0f; // sust flat sum
        S.s_f[13] = 0.0f; // sust crest sum
        S.s_f[14] = 0.0f; // att_seq_sum
        S.s_f[15] = 0.0f; // rough sum_d
        S.s_f[16] = 0.0f; // rough max_d
        S.s_f[17] = 0.0f; // max_spec_jump
        S.s_f[18] = 0.0f; // max_hf_erb_burst
        S.s_f[19] = 0.0f; // early_pitch top1
        S.s_f[20] = 0.0f; // early_pitch top2
        S.s_f[21] = 0.0f; // max_full_erb_burst
        S.s_f[22] = 0.0f; // max_up_erb_jump
        S.s_f[23] = 0.0f; // max_dc_thump
        S.s_f[24] = 0.0f; // max_erb_notch
        S.s_f[26] = 0.0f; // early_bf sum
        S.s_f[27] = 0.0f; // sust_bf sum
        S.s_f[28] = 0.0f; // erb_2d_loss
        S.s_f[29] = 0.0f; // inter_peak_aud_sum
        S.s_f[30] = 0.0f; // inter_peak_sust_sum
        S.s_f[31] = 0.0f; // am_mod_slow
        S.s_early_acf_wk = 0.0f;
        S.s_sust_acf_wk = 0.0f;
        S.s_max_dc_off = 0.0f;
        S.s_early_pow_cnt = 0;
    }
    __syncthreads();
    // Re-zero s_mean_pow prefix that was used as sort scratch in dev_percentile_active
    for (int b = tid; b < n_frames && b < m->n_bins; b += bdim) {
        S.s_mean_pow[b] = 0.0f;
    }
    __syncthreads();
}

__device__ void stft_eval_process_frame(
    StftEvalSmem& S,
    const FeatureMasksGpu* __restrict__ m,
    const GpuAudioFeatures* __restrict__ rf,
    int f,
    int n_frames,
    bool fast_f1_loss,
    int tid,
    int bdim
) {
    const int n_bins = m->n_bins;
    const int gate_f = S.s_i[0];
    const int att_end = S.s_i[2];
    const int early_end = S.s_i[3];
    const int sust_start = S.s_i[4];
    const int sust_mid = S.s_i[5];
    const int rel_end = S.s_i[7];
    const int a_len = S.s_i[8];
    const int sust_s0 = (gate_f > sust_start) ? sust_start : 0;
    const int sust_s1 = gate_f;
    const bool has_sub = (m->has_sub != 0);
    const bool has_inter = (m->has_inter != 0);
    const float f0_f32 = m->f0;
    const float f0_floor = f0_f32 * 0.8f;
    const float dc_max_hz = m->dc_max_hz;
    const int last_aud_f_r = S.s_i[9];
    const int r_end_raw = (last_aud_f_r > gate_f) ? last_aud_f_r : gate_f;
    const int r_end = (r_end_raw < n_frames) ? r_end_raw : n_frames;
    const int rough_s0 = (r_end >= 3) ? 1 : 0;
    const int r_s0 = (r_end > rough_s0 + 1) ? rough_s0 : 0;
    const int r_s1 = r_end;
    const int spec_f0 = (gate_f > 0) ? 1 : 0;

    // 1. Harmonics (Warp 0) + 24-Band ERB (Warp 1)
    if (tid < 32) {
        float h_val = 0.0f;
        if (tid < 16) {
            const int b0 = m->harm_b0[tid];
            const int b1 = m->harm_b1[tid];
            if (b0 >= 0) {
                float mx = 0.0f;
                for (int b = b0; b <= b1; ++b) {
                    const float mag = sqrtf(S.s_pow[b]);
                    if (mag > mx) mx = mag;
                }
                h_val = mx;
            }
        }
        float sq_sum = h_val * h_val;
        #pragma unroll
        for (int off = 8; off > 0; off >>= 1) {
            sq_sum += __shfl_xor_sync(0xFFFFFFFFu, sq_sum, off);
        }
        if (tid < 16) {
            const float h_ref = fmaxf(sqrtf(sq_sum), 1e-4f);
            const float nh = log1pf((h_val / h_ref) * 6.0f) * m->harm_weights[tid];
            if (f < att_end) S.s_harm_att[tid] += nh;
            if (f >= att_end && f < early_end) S.s_harm_early[tid] += nh;
            if (sust_mid > sust_start) {
                if (f >= sust_start && f < sust_mid) S.s_harm_sust_e[tid] += nh;
            } else {
                if (f >= sust_s0 && f < sust_s1) S.s_harm_sust_e[tid] += nh;
            }
            if (gate_f > sust_mid && f >= sust_mid && f < gate_f) S.s_harm_sust_l[tid] += nh;
            if (f >= sust_s0 && f < sust_s1) {
                S.s_harm_sust_sum[tid] += nh;
                S.s_harm_sust_sq[tid] += nh * nh;
            }
            if ((rel_end > gate_f && f >= gate_f && f < rel_end) || (rel_end <= gate_f && f == n_frames - 1)) {
                S.s_harm_rel[tid] += nh;
            }
        }
    } else if (tid < 64) {
        const int bi = tid - 32;
        float erb_s = 0.0f;
        if (bi < 24) {
            const int b0 = m->erb_b0[bi];
            const int b1 = m->erb_b1[bi];
            for (int b = b0; b < b1; ++b) erb_s += S.s_pow[b];
        }
        float max_p = fmaxf(erb_s, 1e-8f);
        #pragma unroll
        for (int off = 16; off > 0; off >>= 1) {
            max_p = fmaxf(max_p, __shfl_xor_sync(0xFFFFFFFFu, max_p, off));
        }
        if (bi < 24) {
            const float ratio = fmaxf(erb_s / max_p, 1e-6f);
            float db = 10.0f * log10f(ratio);
            if (db < -60.0f) db = -60.0f;
            if (db > 0.0f) db = 0.0f;
            const float ne = db / 60.0f + 1.0f;
            S.s_erb_prev2[bi] = S.s_erb_prev1[bi];
            S.s_erb_prev1[bi] = S.s_erb_cur[bi];
            S.s_erb_cur[bi] = ne;
            if (f < att_end) S.s_erb_att[bi] += ne;
            if (sust_mid > sust_start) {
                if (f >= sust_start && f < sust_mid) S.s_erb_sust_e[bi] += ne;
            } else {
                if (f >= sust_s0 && f < sust_s1) S.s_erb_sust_e[bi] += ne;
            }
            if (gate_f > sust_mid && f >= sust_mid && f < gate_f) S.s_erb_sust_l[bi] += ne;
            if (f >= sust_s0 && f < sust_s1) S.s_erb_sust[bi] += ne;
            if (rel_end > gate_f && f >= gate_f && f < rel_end) S.s_erb_rel[bi] += ne;
            const int grid_frames = (rel_end < 1) ? 1 : ((rel_end > n_frames) ? n_frames : rel_end);
            if (f < grid_frames) {
                for (int t = 0; t < 16; ++t) {
                    const int gf0 = (t * grid_frames) / 16;
                    int gf1 = ((t + 1) * grid_frames) / 16;
                    if (gf1 < gf0 + 1) gf1 = gf0 + 1;
                    if (gf1 > grid_frames) gf1 = grid_frames;
                    if (f >= gf0 && f < gf1) S.s_erb_grid[t * 24 + bi] += ne;
                }
            }
        }
    }

    // 2. Sub-rumble, interharmonic, DC ratio, centroid, sustain mean_pow
    float l_tot = 0.0f, l_sub = 0.0f, l_int = 0.0f, l_dc = 0.0f, l_fe = 0.0f, l_wf = 0.0f;
    float l_max_tot_p = 0.0f, l_max_int_p = 0.0f;
    const bool accum_sust = (f >= sust_s0 && f < sust_s1 && S.s_norm_rms[f] >= 0.05f);
    const bool accum_early = (!fast_f1_loss && f >= 1 && f < early_end && S.s_norm_rms[f] >= 0.04f);
    for (int b = tid; b < n_bins; b += bdim) {
        const float p = S.s_pow[b];
        l_tot += p;
        if (p > l_max_tot_p) l_max_tot_p = p;
        if (has_sub && m->sub_mask[b] != 0u) l_sub += p;
        if (has_inter && m->interharm_mask[b] != 0u) {
            l_int += p;
            if (p > l_max_int_p) l_max_int_p = p;
        }
        const float fr = __ldg(&m->freqs[b]);
        if (fr <= dc_max_hz) l_dc += p;
        if (m->valid_f_mask[b] != 0u) {
            const float mag = sqrtf(p);
            l_fe += mag;
            l_wf += mag * fr;
        }
        if (accum_sust) S.s_mean_pow[b] += p;
        if (accum_early) S.s_early_pow[b] += p;
    }
    float tot_p, sub_p, int_p, dc_p, fe_p, wf_p;
    block_reduce_sum6(l_tot, l_sub, l_int, l_dc, l_fe, l_wf, S.s_red, tid, bdim, &tot_p, &sub_p, &int_p, &dc_p, &fe_p, &wf_p);
    float max_tot_p = 0.0f, max_int_p = 0.0f;
    if (has_inter) {
        __syncthreads();
        block_reduce_max2(l_max_tot_p, l_max_int_p, S.s_red, tid, bdim, &max_tot_p, &max_int_p);
    }

    if (tid == 0) {
        const float tot8 = tot_p + 1e-8f;
        S.s_sub_ratio[f] = sub_p / tot8;
        S.s_inter_ratio[f] = int_p / tot8;
        S.s_dc_ratio[f] = dc_p / (tot_p + 1e-9f);
        if (S.s_norm_rms[f] >= 0.05f) {
            // Exact Parseval-matched Hann DC offset ratio: |mean_hann| / rms = sqrt(S.s_pow[0]) / (0.5 * win_len * rms)
            const float dc_denom = fmaxf(0.5f * (float)m->win_len * S.s_rms_env[f], 1e-12f);
            const float dc_off_f = fminf(1.0f, sqrtf(fmaxf(S.s_pow[0], 0.0f)) / dc_denom);
            if (dc_off_f > S.s_max_dc_off) S.s_max_dc_off = dc_off_f;
        }
        const float chz = wf_p / (fe_p + 1e-7f);
        S.s_centroid_oct[f] = log2f(fmaxf(chz, f0_floor) / f0_f32);
        if (accum_sust) S.s_i[10] += 1;
        if (accum_early) S.s_early_pow_cnt += 1;
        if (has_inter) {
            const float pk_ratio = fmaxf(max_int_p / fmaxf(max_tot_p, 1e-12f), 1e-5f);
            const float pk_db = fminf(fmaxf(10.0f * log10f(pk_ratio), -45.0f), 0.0f);
            const float frame_ip = fminf(fmaxf((pk_db + 45.0f) * (1.0f / 45.0f), 0.0f), 1.0f);
            const int aud_end_ip = (S.s_i[9] < n_frames) ? S.s_i[9] : n_frames;
            if (f >= att_end && f < aud_end_ip && S.s_norm_rms[f] >= 0.04f) {
                S.s_f[29] += frame_ip; S.s_i[18] += 1;
            }
            if (f >= sust_s0 && f < sust_s1) {
                S.s_f[30] += frame_ip; S.s_i[19] += 1;
            }
        }

        if (f < a_len) {
            float sq = 0.0f;
            for (int b = 0; b < 24; ++b) {
                const float d = __ldg(&rf->att_erb_seq[f * 24 + b]) - S.s_erb_cur[b];
                sq += d * d * c_loss_erb_w[b];
            }
            S.s_f[14] += sq;
        }

        // ERB Roughness (pairs f-1, f inside r_s0..r_s1)
        if (f > r_s0 && f < r_s1 && S.s_norm_rms[f - 1] >= 0.03f && S.s_norm_rms[f] >= 0.03f) {
            float s = 0.0f;
            for (int b = 0; b < 24; ++b) {
                const float d = S.s_erb_cur[b] - S.s_erb_prev1[b];
                s += d * d * m->erb_error_weights[b];
            }
            const float sd = sqrtf(s);
            S.s_f[15] += sd;
            if (sd > S.s_f[16]) S.s_f[16] = sd;
            S.s_i[13] += 1;
        }

        // Interior spectral jump, upward ERB jump, DC thump & ERB triplet bursts
        if (f >= spec_f0 + 1 && S.s_norm_rms[f - 1] >= 0.05f && S.s_norm_rms[f] >= 0.05f) {
            if (f != gate_f) {
                float* diffs = S.s_tmp_diffs;
                float l1 = 0.0f;
                for (int b = 0; b < 24; ++b) {
                    const float d = fabsf(S.s_erb_cur[b] - S.s_erb_prev1[b]);
                    diffs[b] = d;
                    l1 += d;
                }
                for (int i = 1; i < 24; ++i) {
                    float k = diffs[i]; int j = i - 1;
                    while (j >= 0 && diffs[j] > k) { diffs[j + 1] = diffs[j]; --j; }
                    diffs[j + 1] = k;
                }
                float top6 = 0.0f;
                for (int b = 18; b < 24; ++b) top6 += diffs[b];
                const float sj = 0.4f * (l1 * (1.0f / 24.0f)) + 0.6f * (top6 * (1.0f / 6.0f));
                if (sj > S.s_f[17]) S.s_f[17] = sj;
            }
            const bool has_f2 = (f >= spec_f0 + 2 && S.s_norm_rms[f - 2] >= 0.05f);
            float* up_diffs = S.s_tmp_diffs;
            float up_sum = 0.0f;
            for (int bi = 0; bi < 18; ++bi) {
                const int b = 6 + bi;
                const float u1 = fmaxf(S.s_erb_cur[b] - S.s_erb_prev1[b], 0.0f);
                const float u2 = has_f2 ? fmaxf(S.s_erb_cur[b] - S.s_erb_prev2[b], 0.0f) : 0.0f;
                const float u = fmaxf(u1, 0.85f * u2);
                up_diffs[bi] = u;
                up_sum += u;
            }
            for (int i = 1; i < 18; ++i) {
                float k = up_diffs[i]; int j = i - 1;
                while (j >= 0 && up_diffs[j] > k) { up_diffs[j + 1] = up_diffs[j]; --j; }
                up_diffs[j + 1] = k;
            }
            float top6_up = 0.0f;
            for (int bi = 12; bi < 18; ++bi) top6_up += up_diffs[bi];
            const float uj = 0.4f * (up_sum * (1.0f / 18.0f)) + 0.6f * (top6_up * (1.0f / 6.0f));
            if (uj > S.s_f[22]) S.s_f[22] = uj;

            const float dc_j1 = fmaxf(S.s_dc_ratio[f] - S.s_dc_ratio[f - 1], 0.0f);
            if (dc_j1 > S.s_f[23]) S.s_f[23] = dc_j1;
        }
        // Center frame f-1 burst check (f >= spec_f0 + 2)
        if (f >= spec_f0 + 2 && S.s_norm_rms[f - 2] >= 0.05f && S.s_norm_rms[f - 1] >= 0.05f && S.s_norm_rms[f] >= 0.05f) {
            float hf_sp = 0.0f, full_sp = 0.0f, notch_sum = 0.0f;
            for (int b = 0; b < 24; ++b) {
                const float prev_b = S.s_erb_prev2[b];
                const float cur_b  = S.s_erb_prev1[b];
                const float next_b = S.s_erb_cur[b];
                const float nb = 0.5f * (prev_b + next_b);
                const float diff = cur_b - nb;
                full_sp += fabsf(diff) * m->erb_error_weights[b];
                if (b >= 12 && diff > 0.0f) hf_sp += diff;
                const float bridge = fminf(prev_b, next_b);
                if (bridge > cur_b) notch_sum += (bridge - cur_b);
            }
            const float avg_hf = hf_sp * (1.0f / 12.0f);
            const float avg_notch = notch_sum * (1.0f / 24.0f);
            if (avg_hf > S.s_f[18]) S.s_f[18] = avg_hf;
            if (full_sp > S.s_f[21]) S.s_f[21] = full_sp;
            if (avg_notch > S.s_f[24]) S.s_f[24] = avg_notch;
            const float dc_s2 = fmaxf(S.s_dc_ratio[f - 1] - 0.5f * (S.s_dc_ratio[f - 2] + S.s_dc_ratio[f]), 0.0f);
            if (dc_s2 > S.s_f[23]) S.s_f[23] = dc_s2;
        }
    }
    __syncthreads();

    // 3. Spectral Flatness & Crest Factor
    const int early_flat_end = (gate_f < 7) ? gate_f : 7;
    const bool in_early_flat = (f < early_flat_end);
    const bool in_sust_flat = (f >= sust_s0 && f < sust_s1);
    const int flat_b0 = m->flat_b0;
    const int flat_b1 = m->flat_b1;
    const int n_flat = flat_b1 - flat_b0;
    if (n_flat >= 2 && (in_early_flat || in_sust_flat) && S.s_norm_rms[f] >= 0.05f) {
        float l_sm = 0.0f, l_sp = 0.0f, l_mm = 0.0f;
        for (int b = flat_b0 + tid; b < flat_b1; b += bdim) {
            const float p = S.s_pow[b];
            const float mag = sqrtf(p);
            l_sm += mag;
            l_sp += p;
            if (mag > l_mm) l_mm = mag;
        }
        float sum_m, sum_p, max_m;
        block_reduce_sum2_max1(l_sm, l_sp, l_mm, S.s_red, tid, bdim, &sum_m, &sum_p, &max_m);
        const float inv_nf = 1.0f / (float)n_flat;
        const float mean_m = sum_m * inv_nf;
        const float rms_m = sqrtf(sum_p * inv_nf);
        if (mean_m > 1e-9f && rms_m > 1e-9f) {
            const float m_floor = mean_m * 1e-4f;
            float l_sl = 0.0f;
            for (int b = flat_b0 + tid; b < flat_b1; b += bdim) {
                l_sl += logf(fmaxf(sqrtf(S.s_pow[b]), m_floor));
            }
            const float sum_log = block_reduce_sum(l_sl, S.s_red, tid, bdim);
            if (tid == 0) {
                const float flat_f = fminf(fmaxf(expf(sum_log * inv_nf) / mean_m, 0.0f), 1.0f);
                const float crest_raw = fmaxf(max_m / rms_m, 1.0f);
                const float crest_f = fminf(fmaxf(logf(crest_raw) / (0.5f * logf((float)n_flat)), 0.0f), 1.0f);
                if (in_early_flat) { S.s_f[10] += flat_f; S.s_f[11] += crest_f; S.s_i[11] += 1; }
                if (in_sust_flat)  { S.s_f[12] += flat_f; S.s_f[13] += crest_f; S.s_i[12] += 1; }
            }
            __syncthreads();
        }
    }

    // 3b. Active-Span Spectral Flatness ([50 Hz .. max(1200 Hz, f_98%)] capped at 9500 Hz)
    {
        const int b_act_end = S.s_i[16];
        const int b_min_hi = S.s_i[17];
        const int aud_end_bf = (S.s_i[9] < n_frames) ? S.s_i[9] : n_frames;
        const bool in_early_bf = (f < early_flat_end) && (S.s_norm_rms[f] >= 0.05f);
        const bool in_sust_bf = (f >= sust_s0 && f < aud_end_bf) && (S.s_norm_rms[f] >= 0.04f);
        if (b_act_end > flat_b0 + 1 && (in_early_bf || in_sust_bf)) {
            const int n_act = b_act_end - flat_b0;
            const int warp = tid >> 5;
            const int lane = tid & 31;
            const int chunk = (n_act + 7) >> 3;
            const int w_b0 = flat_b0 + warp * chunk;
            int w_b1 = w_b0 + chunk;
            if (w_b1 > b_act_end) w_b1 = b_act_end;
            float w_p = 0.0f;
            for (int b = w_b0 + lane; b < w_b1; b += 32) {
                w_p += S.s_pow[b];
            }
            w_p = warp_reduce_sum(w_p);
            if (lane == 0) S.s_red[warp] = w_p;
            __syncthreads();
            if (tid == 0) {
                float tot_p_act = 0.0f;
                for (int w = 0; w < 8; ++w) tot_p_act += S.s_red[w];
                int b_hi = -1;
                if (tot_p_act > 1e-18f) {
                    const float target_p = 0.98f * tot_p_act;
                    float cum_p = 0.0f;
                    b_hi = b_act_end - 1;
                    for (int w = 0; w < 8; ++w) {
                        const float next_cum = cum_p + S.s_red[w];
                        const int cb0 = flat_b0 + w * chunk;
                        int cb1 = cb0 + chunk;
                        if (cb1 > b_act_end) cb1 = b_act_end;
                        if (next_cum >= target_p && cb1 - 1 >= b_min_hi) {
                            float rc = cum_p;
                            for (int b = cb0; b < cb1; ++b) {
                                rc += S.s_pow[b];
                                if (rc >= target_p && b >= b_min_hi) { b_hi = b; break; }
                            }
                            break;
                        }
                        cum_p = next_cum;
                    }
                }
                *(int32_t*)&S.s_red[32] = b_hi;
            }
            __syncthreads();
            const int b_hi = *(volatile int32_t*)&S.s_red[32];
            __syncthreads();
            if (b_hi >= flat_b0) {
                const int cnt_act = b_hi - flat_b0 + 1;
                const float inv_cnt = 1.0f / (float)cnt_act;
                float l_sm = 0.0f;
                for (int b = flat_b0 + tid; b <= b_hi; b += bdim) {
                    l_sm += sqrtf(S.s_pow[b]);
                }
                const float sum_m = block_reduce_sum(l_sm, S.s_red, tid, bdim);
                const float mean_m = sum_m * inv_cnt;
                if (mean_m > 1e-9f) {
                    const float m_floor = mean_m * 1e-4f;
                    float l_sl = 0.0f;
                    for (int b = flat_b0 + tid; b <= b_hi; b += bdim) {
                        l_sl += logf(fmaxf(sqrtf(S.s_pow[b]), m_floor));
                    }
                    const float sum_log = block_reduce_sum(l_sl, S.s_red, tid, bdim);
                    if (tid == 0) {
                        const float frame_bf = fminf(fmaxf(expf(sum_log * inv_cnt) / mean_m, 0.0f), 1.0f);
                        if (in_early_bf) { S.s_f[26] += frame_bf; S.s_i[14] += 1; }
                        if (in_sust_bf)  { S.s_f[27] += frame_bf; S.s_i[15] += 1; }
                    }
                    __syncthreads();
                }
            }
        }
    }

    // 4. Early Pitch Deviation (unless fast_f1_loss)
    int early_pitch_end = early_end + 4;
    if (early_pitch_end < 12) early_pitch_end = 12;
    if (early_pitch_end > gate_f) early_pitch_end = gate_f;
    if (early_pitch_end > n_frames) early_pitch_end = n_frames;
    if (!fast_f1_loss && f >= 1 && f < early_pitch_end && early_pitch_end > 2 && f0_f32 >= 40.0f
        && S.s_norm_rms[f] >= 0.08f && tot_p > 1e-10f) {
        const float df_hz = (float)m->sr / (float)m->m_main;
        const float inv_df_hz = 1.0f / df_hz;
        const float nyq_hz = (float)m->sr * 0.45f;
        if (tid < 73) {
            const int q = -24 + tid;
            const float st = (float)q * 0.5f;
            const float fc = f0_f32 * exp2f(st * (1.0f / 12.0f));
            float score = 0.0f;
            if (fc >= 45.0f && fc * 2.0f < nyq_hz) {
                auto cb_f = [&](float f_c) -> float {
                    if (f_c >= nyq_hz || f_c < 30.0f) return 0.0f;
                    const float bw = fmaxf(f_c * 0.035f, df_hz * 0.65f);
                    int b0 = (int)floorf((f_c - bw) * inv_df_hz); if (b0 < 1) b0 = 1;
                    int b1 = (int)ceilf((f_c + bw) * inv_df_hz); if (b1 > n_bins - 1) b1 = n_bins - 1;
                    float pk = 0.0f;
                    for (int b = b0; b <= b1; ++b) { if (S.s_pow[b] > pk) pk = S.s_pow[b]; }
                    return pk;
                };
                const float h1 = cb_f(fc), h2 = cb_f(2.0f * fc), h3 = cb_f(3.0f * fc), h4 = cb_f(4.0f * fc);
                const float base_w = (fabsf(st) <= 0.50f) ? 1.15f : 1.0f;
                score = base_w * (h1 + 0.70f * h2 + 0.50f * h3 + 0.35f * h4) / tot_p;
            }
            S.s_red[tid] = score;
            S.s_red[128 + tid] = st;
        }
        __syncthreads();
        if (tid == 0) {
            float best_sc = 0.0f, best_st = 0.0f;
            for (int i = 0; i < 73; ++i) {
                if (S.s_red[i] > best_sc) { best_sc = S.s_red[i]; best_st = S.s_red[128 + i]; }
            }
            if (best_sc >= 0.35f) {
                const float d = fabsf(best_st);
                if (d >= S.s_f[19]) { S.s_f[20] = S.s_f[19]; S.s_f[19] = d; }
                else if (d > S.s_f[20]) { S.s_f[20] = d; }
            }
        }
        __syncthreads();
    }
}

__device__ float stft_eval_finalize_loss(
    StftEvalSmem& S,
    const FeatureMasksGpu* __restrict__ m,
    const GpuAudioFeatures* __restrict__ rf,
    int n_frames,
    float cand_raw_rms,
    float cand_raw_peak,
    float cand_env_peak,
    float vel_dyn,
    float brightness,
    float static_pitch_loss,
    uint8_t genome_ad,
    uint8_t genome_gatetimer,
    uint8_t multispeed,
    bool fast_f1_loss,
    int tid,
    int bdim
) {
    const int n_bins = m->n_bins;
    const int gate_f = S.s_i[0];
    const int att_end = S.s_i[2];
    const int early_end = S.s_i[3];
    const int sust_start = S.s_i[4];
    const int sust_mid = S.s_i[5];
    const int rel_mid = S.s_i[6];
    const int rel_end = S.s_i[7];
    const int a_len = S.s_i[8];
    const int last_aud_f = S.s_i[9];
    const int sust_s0 = (gate_f > sust_start) ? sust_start : 0;
    const int sust_s1 = gate_f;
    const int active_sust_cnt = S.s_i[10];

    // Stage B2: Chroma + sust_fine_spec[48] from S.s_mean_pow[0..n_bins-1]
    float l_tot_p = 0.0f;
    for (int b = tid; b < n_bins; b += bdim) {
        l_tot_p += S.s_mean_pow[b];
    }
    if (tid < 12) S.s_chroma[tid] = 0.0f;
    if (tid < 48) S.s_fine[tid] = 0.0f;
    const float tot_p = block_reduce_sum(l_tot_p, S.s_red, tid, bdim);

    if (active_sust_cnt > 0 && m->f0 >= 40.0f) {
        if (tid < 12) {
            float acc = 0.0f;
            for (int b = 1; b < n_bins; ++b) {
                if ((int)__ldg(&m->chroma_cls[b]) == tid) {
                    const float mp = fmaxf(S.s_mean_pow[b], 0.0f);
                    acc += sqrtf(mp) * __ldg(&m->chroma_w[b]);
                }
            }
            S.s_chroma[tid] = acc;
        } else if (tid < 60) {
            const int target_fbi = tid - 12;
            float acc = 0.0f;
            for (int b = 1; b < n_bins; ++b) {
                if ((int)__ldg(&m->fine48_bin[b]) == target_fbi) {
                    acc += fmaxf(S.s_mean_pow[b], 0.0f);
                }
            }
            S.s_fine[target_fbi] = acc;
        }
        __syncthreads();
        if (tid < 32) {
            const float cv = (tid < 12) ? S.s_chroma[tid] : 0.0f;
            float n2 = cv * cv;
            #pragma unroll
            for (int off = 16; off > 0; off >>= 1) n2 += __shfl_xor_sync(0xFFFFFFFFu, n2, off);
            if (tid < 12) {
                const float cn = sqrtf(n2);
                S.s_chroma[tid] = (cn > 1e-9f) ? (cv / cn) : 0.0f;
            }
        }
        if (tot_p > 1e-10f && tid < 48) {
            const float ratio = fmaxf(S.s_fine[tid] / fmaxf(tot_p, 1e-12f), 1e-6f);
            float db = 10.0f * log10f(ratio);
            if (db < -50.0f) db = -50.0f;
            if (db > 0.0f) db = 0.0f;
            S.s_fine[tid] = db * 0.02f + 1.0f;
        } else if (tid < 48) {
            S.s_fine[tid] = 0.0f;
        }
    } else {
        if (tid < 12) S.s_chroma[tid] = 0.0f;
        if (tid < 48) S.s_fine[tid] = 0.0f;
    }
    __syncthreads();

    // Early & Sustain Wiener-Khinchin Pitch Periodicity MUST run before Stage F1 reuses S.s_mean_pow as s_vwork!
    if (!fast_f1_loss && m->f0 >= 40.0f) {
        if (S.s_early_pow_cnt > 0) {
            const float e_acf = dev_wiener_khinchin_acf(S.s_early_pow, m, S.s_red, tid, bdim);
            if (tid == 0) S.s_early_acf_wk = e_acf;
            __syncthreads();
        }
        if (S.s_i[10] > 0) {
            const float s_acf = dev_wiener_khinchin_acf(S.s_mean_pow, m, S.s_red, tid, bdim);
            if (tid == 0) S.s_sust_acf_wk = s_acf;
            __syncthreads();
        }
    }

    // Stage F1: Fast (8..25 Hz) and Slow (2.5..8.0 Hz) AM-Tremolo on S.s_norm_rms[sust_s0..last_aud_f]
    if (last_aud_f >= sust_s0 + 8) {
        const int n_am = last_aud_f - sust_s0;
        float* s_vwork = S.s_mean_pow; // safe reuse after Stage B2
        const float n_f = (float)n_am;
        const float inv_n = 1.0f / n_f;
        const float mean_t = 0.5f * (n_f - 1.0f);
        const float den = n_f * (n_f * n_f - 1.0f) * (1.0f / 12.0f);
        float l_sy = 0.0f, l_sty = 0.0f;
        for (int i = tid; i < n_am; i += bdim) {
            const float y = S.s_norm_rms[sust_s0 + i];
            l_sy += y;
            l_sty += ((float)i - mean_t) * y;
        }
        float sum_y = 0.0f, sum_ty = 0.0f, d_unused = 0.0f;
        block_reduce_sum2_max1(l_sy, l_sty, 0.0f, S.s_red, tid, bdim, &sum_y, &sum_ty, &d_unused);
        const float slope = (den > 1e-12f) ? (sum_ty / den) : 0.0f;
        const float intercept = sum_y * inv_n - slope * mean_t;
        const float w_den = (n_am > 1) ? (float)(n_am - 1) : 1.0f;
        for (int i = tid; i < n_am; i += bdim) {
            const float det = S.s_norm_rms[sust_s0 + i] - (intercept + slope * (float)i);
            const float w = (n_am > 1) ? (0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / w_den)) : 1.0f;
            s_vwork[i] = det * w;
        }
        __syncthreads();
        const int n_abins = n_am / 2 + 1;
        const float a_df = (float)RESID_PAL_FPS / (float)n_am;
        float l_a2 = 0.0f;
        float l_s2 = 0.0f;
        if (tid < n_abins) {
            const float af = (float)tid * a_df;
            if ((af >= 2.5f && af < 8.0f) || (af >= 8.0f && af <= 25.0f)) {
                const float ang_base = -2.0f * 3.14159265358979323846f * (float)tid / (float)n_am;
                float re = 0.0f, im = 0.0f;
                for (int i = 0; i < n_am; ++i) {
                    float s, c;
                    __sincosf(ang_base * (float)i, &s, &c);
                    const float x = s_vwork[i];
                    re += x * c;
                    im += x * s;
                }
                const float p2 = re * re + im * im;
                if (af < 8.0f) l_s2 = p2;
                else l_a2 = p2;
            }
        }
        float sum_a2, sum_s2, dum_m;
        block_reduce_sum2_max1(l_a2, l_s2, 0.0f, S.s_red, tid, bdim, &sum_a2, &sum_s2, &dum_m);
        if (tid == 0) {
            const float am_norm = fmaxf((float)n_am * 0.612f, 1.0f);
            S.s_f[25] = fminf(sqrtf(sum_a2 * 2.0f) / am_norm, 1.0f);
            S.s_f[31] = fminf(sqrtf(sum_s2 * 2.0f) / am_norm, 1.0f);
        }
    } else if (tid == 0) {
        S.s_f[25] = 0.0f;
        S.s_f[31] = 0.0f;
    }
    __syncthreads();

    // Stage F2: 16x24 2D-ERB Structural Loss (parallel across 256 threads)
    {
        const int grid_frames = (rel_end < 1) ? 1 : ((rel_end > n_frames) ? n_frames : rel_end);
        for (int idx = tid; idx < 16 * 24; idx += bdim) {
            const int t = idx / 24;
            const int gf0 = (t * grid_frames) / 16;
            int gf1 = ((t + 1) * grid_frames) / 16;
            if (gf1 < gf0 + 1) gf1 = gf0 + 1;
            if (gf1 > grid_frames) gf1 = grid_frames;
            S.s_erb_grid[idx] /= (float)(gf1 - gf0);
        }
        __syncthreads();

        float l_sx = 0.0f, l_sy = 0.0f, l_asq = 0.0f, l_acnt = 0.0f;
        for (int idx = tid; idx < 16 * 24; idx += bdim) {
            const float x = __ldg(&rf->erb_grid_16x24[idx]);
            const float y = S.s_erb_grid[idx];
            l_sx += x;
            l_sy += y;
            if (x > 0.10f || y > 0.10f) {
                const float d = y - x;
                l_asq += d * d;
                l_acnt += 1.0f;
            }
        }
        float sum_x, sum_y, act_sq, act_cnt_f, dum4, dum5;
        block_reduce_sum6(l_sx, l_sy, l_asq, l_acnt, 0.0f, 0.0f, S.s_red, tid, bdim,
                          &sum_x, &sum_y, &act_sq, &act_cnt_f, &dum4, &dum5);
        __syncthreads();

        const float mean_x = sum_x * (1.0f / 384.0f);
        const float mean_y = sum_y * (1.0f / 384.0f);
        float l_cov = 0.0f, l_vx = 0.0f, l_vy = 0.0f;
        for (int idx = tid; idx < 16 * 24; idx += bdim) {
            const float dx = __ldg(&rf->erb_grid_16x24[idx]) - mean_x;
            const float dy = S.s_erb_grid[idx] - mean_y;
            l_cov += dx * dy;
            l_vx += dx * dx;
            l_vy += dy * dy;
        }
        float cov, var_x, var_y, d3, d4, d5;
        block_reduce_sum6(l_cov, l_vx, l_vy, 0.0f, 0.0f, 0.0f, S.s_red, tid, bdim,
                          &cov, &var_x, &var_y, &d3, &d4, &d5);
        __syncthreads();

        float sust_band_ex_max = 0.0f;
        if (tid < 32) {
            float ex_mean = 0.0f;
            if (tid < 24) {
                float ex_sum = 0.0f;
                for (int t = 4; t < 16; ++t) {
                    const int idx_2d = t * 24 + tid;
                    ex_sum += S.s_erb_grid[idx_2d] - __ldg(&rf->erb_grid_16x24[idx_2d]);
                }
                ex_mean = fmaxf(ex_sum * (1.0f / 12.0f) - 0.05f, 0.0f);
            }
            #pragma unroll
            for (int off = 16; off > 0; off >>= 1) {
                ex_mean = fmaxf(ex_mean, __shfl_xor_sync(0xFFFFFFFFu, ex_mean, off));
            }
            sust_band_ex_max = ex_mean;
        }
        if (tid == 0) {
            const float spec_delta = (act_cnt_f > 0.5f) ? sqrtf(act_sq / act_cnt_f) : 0.0f;
            const float denom = sqrtf(var_x * var_y);
            const float corr_2d = (denom > 1e-9f) ? fminf(fmaxf(cov / denom, -1.0f), 1.0f) : 0.0f;
            const float corr_d = fminf(fmaxf(1.0f - corr_2d, 0.0f), 2.0f);
            S.s_f[28] = 0.28f * corr_d
                + 0.65f * corr_d * corr_d
                + 0.45f * spec_delta * spec_delta
                + 0.65f * sust_band_ex_max * sust_band_ex_max;
        }
        __syncthreads();
    }

    if (tid != 0) return 0.0f;

    const int32_t nf = (rf->n_frames < n_frames) ? rf->n_frames : n_frames;
    if (nf < 2) return 0.0f;

    const int32_t r_gf = rf->gate_frames;
    const float dur_weight = sqrtf(fminf(fmaxf((float)r_gf / 25.0f, 0.4f), 3.0f));
    const float tick_ms = 20.0f / (float)((multispeed >= 1u) ? multispeed : 1u);

    const float env_starv = fmaxf(logf(0.98f / fmaxf(cand_env_peak, 1e-3f)), 0.0f);
    const float cand_att_ms = c_loss_att_ms[(genome_ad >> 4) & 0x0Fu];
    const float raw_gate_ms = fmaxf((float)r_gf * 20.0f, 30.0f);
    const float gt_cut_ms = ((genome_gatetimer & 0x40u) != 0u)
        ? 0.0f
        : fminf((float)(genome_gatetimer & 0x3Fu) * tick_ms, 35.0f);
    const float eff_gate_ms = fmaxf(raw_gate_ms - gt_cut_ms, 25.0f);
    const float att_lag_ex = fmaxf((cand_att_ms / eff_gate_ms) - 0.30f, 0.0f);
    const float att_lag_w = 4.5f;
    const float peak_deficit = fmaxf(logf(0.25f / fmaxf(cand_raw_peak, 1e-4f)), 0.0f);
    const float peak_ceil = fmaxf(rf->raw_peak, 1.65f);
    const float peak_excess = fmaxf(cand_raw_peak - peak_ceil, 0.0f);
    const float sust_rms_scale = fminf(fmaxf(rf->sust_late_rms / 0.35f, 0.0f), 1.0f);
    const float target_rms = fmaxf(rf->raw_rms, 0.24f * sust_rms_scale) * fminf(fmaxf(vel_dyn, 0.20f), 1.0f);
    const float rms_deficit = fmaxf(logf(target_rms / fmaxf(cand_raw_rms, 1e-4f)), 0.0f);
    const float headroom_loss = 3.0f * env_starv * env_starv
        + att_lag_w * att_lag_ex * att_lag_ex
        + 0.5f * peak_deficit * peak_deficit
        + 3.0f * peak_excess * peak_excess
        + (1.2f * sust_rms_scale) * rms_deficit * rms_deficit;

    float env_sum = 0.0f, db_l1_sum = 0.0f, db_l2_sum = 0.0f, tail_cut_sum = 0.0f, tail_cut_w = 0.0f;
    const int32_t tail_start = ((r_gf / 4) > 2) ? (r_gf / 4) : 2;
    const int32_t rel_s = (r_gf < nf) ? r_gf : nf;
    float rel_rms_sum = 0.0f, rel_db_sum = 0.0f, rel_drop_def_sum = 0.0f, rel_slope_err_sum = 0.0f;
    int32_t rel_drop_cnt = 0;
    float prev_rlin = 0.0f, prev_clin = 0.0f, prev_rdb = 0.0f, prev_cdb = 0.0f;
    for (int32_t i = 0; i < nf; ++i) {
        const float rlin = __ldg(&rf->rms[i]);
        const float clin = S.s_norm_rms[i];
        const float rdb = loss_rms_to_db_norm(rlin);
        const float cdb = loss_rms_to_db_norm(clin);
        const float d = rlin - clin;
        env_sum += d * d;
        const float dd = rdb - cdb;
        db_l1_sum += fabsf(dd);
        db_l2_sum += dd * dd;
        if (i >= tail_start && rdb > 0.0f) {
            const float w = rdb * rdb;
            const float def = fmaxf(rdb - cdb, 0.0f);
            tail_cut_sum += w * def * def;
            tail_cut_w += w;
        }
        if (i >= rel_s) {
            rel_rms_sum += d * d;
            rel_db_sum += dd * dd;
            if (rlin >= 0.06f) {
                const float def = fmaxf(rdb - cdb, 0.0f);
                rel_drop_def_sum += def * def;
                rel_drop_cnt++;
            }
            if (i > rel_s) {
                rel_slope_err_sum += fabsf((rdb - prev_rdb) - (cdb - prev_cdb))
                    + fabsf((rlin - prev_rlin) - (clin - prev_clin));
            }
            prev_rlin = rlin; prev_clin = clin; prev_rdb = rdb; prev_cdb = cdb;
        }
    }
    const float inv_nf = 1.0f / (float)nf;
    const float env_loss = env_sum * inv_nf;
    const float tail_cut_loss = (tail_cut_w > 1e-6f) ? (tail_cut_sum / tail_cut_w) : 0.0f;
    const float env_db_loss = 0.5f * (db_l1_sum * inv_nf) + (db_l2_sum * inv_nf) + 0.8f * tail_cut_loss;
    float rel_env_loss = 0.0f;
    if (nf > rel_s + 1) {
        const float rel_len = (float)(nf - rel_s);
        rel_env_loss = (rel_rms_sum / rel_len) + 1.2f * (rel_db_sum / rel_len)
            + 1.8f * ((rel_drop_cnt > 0) ? (rel_drop_def_sum / (float)rel_drop_cnt) : 0.0f)
            + 1.5f * (rel_slope_err_sum / (float)(nf - rel_s - 1));
    }

    const int32_t r_nf = rf->n_frames;
    int32_t ref_t50 = r_gf, ref_t90 = r_gf;
    const int32_t r_t_end = (r_gf < r_nf) ? r_gf : r_nf;
    for (int32_t t = 0; t < r_t_end; ++t) {
        const float v = __ldg(&rf->rms[t]);
        if (ref_t50 == r_gf && v >= 0.50f) ref_t50 = t;
        if (v >= 0.90f) { ref_t90 = t; break; }
    }
    int32_t cand_t50 = gate_f, cand_t90 = gate_f;
    const int32_t c_t_end = (gate_f < n_frames) ? gate_f : n_frames;
    for (int32_t t = 0; t < c_t_end; ++t) {
        const float v = S.s_norm_rms[t];
        if (cand_t50 == gate_f && v >= 0.50f) cand_t50 = t;
        if (v >= 0.90f) { cand_t90 = t; break; }
    }
    const float d_t50 = log2f(((float)cand_t50 + 3.0f) / ((float)ref_t50 + 3.0f)) / 1.5f;
    const float d_t90 = log2f(((float)cand_t90 + 3.0f) / ((float)ref_t90 + 3.0f)) / 1.5f;
    const float env_ramp_loss = 0.16f * d_t50 * d_t50 + 0.18f * d_t90 * d_t90;

    float cand_se_r = S.s_norm_rms[n_frames - 1];
    if (sust_mid > sust_start) {
        float s = 0.0f;
        for (int f = sust_start; f < sust_mid; ++f) s += S.s_norm_rms[f];
        cand_se_r = s / (float)(sust_mid - sust_start);
    }
    float cand_sl_r = cand_se_r;
    if (gate_f > sust_mid) {
        float s = 0.0f;
        for (int f = sust_mid; f < gate_f; ++f) s += S.s_norm_rms[f];
        cand_sl_r = s / (float)(gate_f - sust_mid);
    }
    float cand_rl_r = 0.0f;
    if (rel_mid > gate_f) {
        float s = 0.0f;
        for (int f = gate_f; f < rel_mid; ++f) s += S.s_norm_rms[f];
        cand_rl_r = s / (float)(rel_mid - gate_f);
    }
    float cand_rll_r = 0.0f;
    if (n_frames > rel_mid) {
        float s = 0.0f;
        for (int f = rel_mid; f < n_frames; ++f) s += S.s_norm_rms[f];
        cand_rll_r = s / (float)(n_frames - rel_mid);
    }
    const float decay_drop_loss = 0.45f * ((rf->sust_early_rms - cand_se_r) * (rf->sust_early_rms - cand_se_r)
        + (rf->sust_late_rms - cand_sl_r) * (rf->sust_late_rms - cand_sl_r))
        + 0.25f * (rf->rel_rms - cand_rl_r) * (rf->rel_rms - cand_rl_r)
        + 0.45f * (rf->rel_late_rms - cand_rll_r) * (rf->rel_late_rms - cand_rll_r);
    const float sust_late_def = fmaxf(rf->sust_late_rms - cand_sl_r, 0.0f);
    const float tail_collapse_loss = 4.0f * tail_cut_loss
        + 12.0f * tail_cut_loss * tail_cut_loss
        + 3.2f * sust_late_def * sust_late_def;

    float rel_def_loss = 0.0f;
    if (rf->rel_rms > 0.08f) {
        const float d = fmaxf(rf->rel_rms - cand_rl_r - 0.04f, 0.0f) / 0.25f;
        rel_def_loss = 0.35f * d * d;
    }

    int ed_len = (gate_f < 16) ? gate_f : 16;
    ed_len = (ed_len > 1) ? (ed_len - 1) : 0;
    if (ed_len > 15) ed_len = 15;
    const int32_t n_ed = (rf->early_decay_len < ed_len) ? rf->early_decay_len : ed_len;
    float early_decay_loss = 0.0f;
    if (n_ed >= 2) {
        float l1_sum = 0.0f, slope_sum = 0.0f, prev_r = 0.0f, prev_c = 0.0f;
        for (int32_t k = 0; k < n_ed; ++k) {
            const float rv = __ldg(&rf->early_decay_curve[k]);
            const float cv = S.s_norm_rms[1 + k];
            l1_sum += fabsf(rv - cv);
            if (k > 0) slope_sum += fabsf((rv - prev_r) - (cv - prev_c));
            prev_r = rv; prev_c = cv;
        }
        early_decay_loss = (l1_sum / (float)n_ed) + 1.5f * (slope_sum / (float)(n_ed - 1));
    }

    const float att_seq_loss = (a_len > 0) ? (S.s_f[14] / (float)a_len) : 0.0f;

    float early_pitch_loss = 0.0f;
    if (!fast_f1_loss && rf->tonal_strength >= 0.35f && rf->p95_pitch_dev_cents < 40.0f) {
        const float ex = fmaxf(S.s_f[20] - rf->early_pitch_dev_st - 0.65f, 0.0f);
        early_pitch_loss = 1.8f * ex + 2.5f * ex * ex;
    }

    // Harmonics H1..H16 + fine48
    const float inv_att = 1.0f / (float)att_end;
    const bool has_early = (early_end > att_end);
    const float inv_early = has_early ? (1.0f / (float)(early_end - att_end)) : inv_att;
    const bool has_se = (sust_mid > sust_start);
    const int n_sust_cnt = sust_s1 - sust_s0;
    const float inv_se = has_se ? (1.0f / (float)(sust_mid - sust_start)) : ((n_sust_cnt > 0) ? (1.0f / (float)n_sust_cnt) : 0.0f);
    const bool has_sl = (gate_f > sust_mid);
    const float inv_sl = has_sl ? (1.0f / (float)(gate_f - sust_mid)) : 1.0f;
    const bool has_rel = (rel_end > gate_f);
    const float inv_rel = has_rel ? (1.0f / (float)(rel_end - gate_f)) : 1.0f;

    float early_h_sum = 0.0f, sust_h_sum = 0.0f, rel_h_sum = 0.0f, sust_h_inv_max = 0.0f, sust_h_def_max = 0.0f, low_h14_sum = 0.0f;
    float low_h_slope_sq_sum = 0.0f, prev_ref_h = 0.0f, prev_cand_h = 0.0f;
    for (int i = 0; i < 16; ++i) {
        const float ah = S.s_harm_att[i] * inv_att;
        const float eh = has_early ? (S.s_harm_early[i] * inv_early) : ah;
        const float she = S.s_harm_sust_e[i] * inv_se;
        const float shl = has_sl ? (S.s_harm_sust_l[i] * inv_sl) : she;
        float flick = 0.0f;
        if (n_sust_cnt > 1) {
            const float mh = S.s_harm_sust_sum[i] / (float)n_sust_cnt;
            flick = sqrtf(fmaxf(S.s_harm_sust_sq[i] / (float)n_sust_cnt - mh * mh, 0.0f));
        }
        const float rh = S.s_harm_rel[i] * inv_rel;

        const float de = __ldg(&rf->early_harm[i]) - eh;
        const float rse = __ldg(&rf->sust_harm_early[i]);
        const float rsl = __ldg(&rf->sust_harm_late[i]);
        const float dse = rse - she;
        const float dsl = rsl - shl;
        const float dsf = __ldg(&rf->sust_harm_flicker[i]) - flick;
        const float dr = __ldg(&rf->rel_harm[i]) - rh;
        early_h_sum += de * de;
        sust_h_sum += 0.45f * dse * dse + 0.55f * dsl * dsl + dsf * dsf;
        const float ref_h = 0.45f * rse + 0.55f * rsl;
        const float cand_h = 0.45f * she + 0.55f * shl;
        if (ref_h > 0.20f) {
            const float def_h = fmaxf(ref_h - cand_h - 0.10f, 0.0f);
            if (def_h > sust_h_def_max) sust_h_def_max = def_h;
        }
        if (i >= 1 && i < 6) {
            const float d_slope = (prev_ref_h - ref_h) - (prev_cand_h - cand_h);
            low_h_slope_sq_sum += d_slope * d_slope;
        }
        prev_ref_h = ref_h;
        prev_cand_h = cand_h;
        if (i >= 1) {
            const float ex_h = fmaxf(0.45f * (she - rse) + 0.55f * (shl - rsl) - 0.08f, 0.0f);
            if (ex_h > sust_h_inv_max) sust_h_inv_max = ex_h;
        }
        rel_h_sum += dr * dr;
        if (i < 4) low_h14_sum += 0.25f * de * de + 0.35f * dse * dse + 0.40f * dsl * dsl;
    }
    const float low_h_slope_loss = low_h_slope_sq_sum * (1.0f / 5.0f);
    float sust_fine_excess_max = 0.0f;
    float sust_fine_excess_sq_sum = 0.0f;
    float sust_fine_deficit_sq_sum = 0.0f;
    float sust_fine_prom_max = 0.0f;
    float sust_fine_prom_sq_sum = 0.0f;
    for (int b = 0; b < 48; ++b) {
        const float rf_s = __ldg(&rf->sust_fine_spec[b]);
        const float cf_s = S.s_fine[b];
        const float ex_f = fmaxf((cf_s - rf_s) - 0.10f, 0.0f);
        if (ex_f > sust_fine_excess_max) sust_fine_excess_max = ex_f;
        sust_fine_excess_sq_sum += ex_f * ex_f;
        if (rf_s > 0.25f) {
            const float def_f = fmaxf(rf_s - cf_s - 0.12f, 0.0f);
            sust_fine_deficit_sq_sum += def_f * def_f;
        }
        if (b >= 1 && b < 47) {
            const float r_base = 0.5f * (__ldg(&rf->sust_fine_spec[b - 1]) + __ldg(&rf->sust_fine_spec[b + 1]));
            const float c_base = 0.5f * (S.s_fine[b - 1] + S.s_fine[b + 1]);
            const float r_prom = fmaxf(rf_s - r_base, 0.0f);
            const float c_prom = fmaxf(cf_s - c_base, 0.0f);
            const float aud_w = fminf(fmaxf((cf_s - 0.25f) * (1.0f / 0.35f), 0.0f), 1.0f);
            const float prom_ex = fmaxf(c_prom - r_prom - 0.06f, 0.0f) * aud_w;
            if (prom_ex > sust_fine_prom_max) sust_fine_prom_max = prom_ex;
            sust_fine_prom_sq_sum += prom_ex * prom_ex;
        }
    }
    const float sust_fine_excess_mean_sq = sust_fine_excess_sq_sum * (1.0f / 48.0f);
    const float sust_fine_deficit_mean_sq = sust_fine_deficit_sq_sum * (1.0f / 48.0f);
    const float sust_fine_prom_mean_sq = sust_fine_prom_sq_sum * (1.0f / 46.0f);

    // 24-Band ERB losses
    const float b_clamp = fminf(fmaxf(brightness, -1.0f), 1.0f) * 0.10f;
    const bool use_tilt = (brightness != 0.0f);
    float se_e_loss = 0.0f, se_l_loss = 0.0f, re_loss = 0.0f, ae_loss = 0.0f;
    float max_w_abs = 0.0f, sust_inv_max = 0.0f, pres_sum = 0.0f;
    float pres_m_sum = 0.0f, pres_m_max = 0.0f, ap_sum = 0.0f;
    float shf_sum = 0.0f, shf_max = 0.0f, ahf_sum = 0.0f;
    float shf_m_sum = 0.0f, shf_m_max = 0.0f, ahf_m_sum = 0.0f;
    for (int b = 0; b < 24; ++b) {
        const float ae = S.s_erb_att[b] * inv_att;
        const float see = S.s_erb_sust_e[b] * inv_se;
        const float sel = has_sl ? (S.s_erb_sust_l[b] * inv_sl) : see;
        const float re = has_rel ? (S.s_erb_rel[b] * inv_rel) : sel;

        const float shift = use_tilt ? (b_clamp * c_loss_erb_tilt[b]) : 0.0f;
        const float w_b = c_loss_erb_w[b];
        const float ref_se = fminf(fmaxf(__ldg(&rf->sust_erb_early[b]) + shift, 0.0f), 1.0f);
        const float ref_sl = fminf(fmaxf(__ldg(&rf->sust_erb_late[b]) + shift, 0.0f), 1.0f);
        const float ref_r  = fminf(fmaxf(__ldg(&rf->rel_erb[b]) + shift, 0.0f), 1.0f);
        const float ref_a  = fminf(fmaxf(__ldg(&rf->att_erb[b]) + shift, 0.0f), 1.0f);

        const float sd_e = see - ref_se;
        const float sd_l = sel - ref_sl;
        const float sd = 0.45f * sd_e + 0.55f * sd_l;
        const float rd = re - ref_r;
        const float ad = ae - ref_a;
        se_e_loss += sd_e * sd_e * w_b;
        se_l_loss += sd_l * sd_l * w_b;
        re_loss += rd * rd * w_b;
        ae_loss += ad * ad * w_b;
        const float w_abs = fabsf(sd) * sqrtf(c_loss_erb_pk_w[b]);
        if (w_abs > max_w_abs) max_w_abs = w_abs;
        const float inv_ex = fmaxf(sd - 0.04f, 0.0f);
        if (inv_ex > sust_inv_max) sust_inv_max = inv_ex;
        if (b >= LOSS_ERB_PRES_B0 && b < LOSS_ERB_PRES_B1) {
            pres_sum += 0.45f * sd_e * sd_e + 0.55f * sd_l * sd_l;
            ap_sum += ad * ad;
            const float me = fmaxf(-sd_e, 0.0f), ml = fmaxf(-sd_l, 0.0f);
            pres_m_sum += 0.45f * me * me + 0.55f * ml * ml;
            const float sm = fmaxf(ml, me * 0.85f);
            if (sm > pres_m_max) pres_m_max = sm;
        }
        if (b >= LOSS_ERB_HF_B0) {
            const float sep = fmaxf(sd_e, 0.0f), slp = fmaxf(sd_l, 0.0f), ap = fmaxf(ad, 0.0f);
            shf_sum += 0.45f * sep * sep + 0.55f * slp * slp;
            const float sex = fmaxf(slp, sep * 0.85f);
            if (sex > shf_max) shf_max = sex;
            ahf_sum += ap * ap;
            const float me = fmaxf(-sd_e, 0.0f), ml = fmaxf(-sd_l, 0.0f), ma = fmaxf(-ad, 0.0f);
            shf_m_sum += 0.45f * me * me + 0.55f * ml * ml;
            const float sm = fmaxf(ml, me * 0.85f);
            if (sm > shf_m_max) shf_m_max = sm;
            ahf_m_sum += ma * ma;
        }
    }
    const float sust_erb_loss = 0.45f * se_e_loss + 0.55f * se_l_loss;
    const float presence_erb_loss = (pres_sum + 0.55f * ap_sum) * LOSS_ERB_SUBBAND_INV;
    const float presence_missing_loss = (pres_m_sum * LOSS_ERB_SUBBAND_INV) + 0.40f * pres_m_max * pres_m_max;
    const float hf_harsh_loss = (shf_sum * LOSS_ERB_SUBBAND_INV) + 0.50f * shf_max * shf_max + 0.65f * (ahf_sum * LOSS_ERB_SUBBAND_INV);
    const float hf_missing_loss = (shf_m_sum * LOSS_ERB_SUBBAND_INV) + 0.50f * shf_m_max * shf_m_max + 0.40f * (ahf_m_sum * LOSS_ERB_SUBBAND_INV);
    const float rel_hang_ex = fmaxf(cand_rll_r - rf->rel_late_rms - 0.05f, 0.0f);
    const float sust_hang_ex = fmaxf(cand_sl_r - rf->sust_late_rms - 0.08f, 0.0f);
    const float hang_loss = 0.65f * rel_hang_ex * rel_hang_ex + 0.45f * sust_hang_ex * sust_hang_ex;

    // Roughness & AM-Flutter
    float sample_loss = headroom_loss
        + 0.16f * env_loss + 0.24f * env_db_loss + tail_collapse_loss + 0.18f * early_decay_loss
        + 0.07f * decay_drop_loss + rel_def_loss + 0.22f * rel_env_loss + hang_loss
        + env_ramp_loss
        + 0.14f * att_seq_loss + static_pitch_loss + early_pitch_loss
        + 0.05f * (early_h_sum * (1.0f / 16.0f)) + 0.15f * (sust_h_sum * (1.0f / 16.0f))
        + 0.45f * sust_h_inv_max * sust_h_inv_max + 0.18f * sust_h_def_max * sust_h_def_max
        + 0.75f * sust_fine_excess_max * sust_fine_excess_max + 0.60f * sust_fine_excess_mean_sq
        + 0.25f * sust_fine_deficit_mean_sq
        + 1.50f * sust_fine_prom_max * sust_fine_prom_max
        + 1.20f * sust_fine_prom_mean_sq
        + 0.12f * (low_h14_sum * 0.25f) + 0.10f * low_h_slope_loss + 0.03f * (rel_h_sum * (1.0f / 16.0f))
        + 0.22f * sust_erb_loss + 0.05f * re_loss + 0.05f * ae_loss
        + 0.06f * max_w_abs * max_w_abs + 0.65f * sust_inv_max * sust_inv_max
        + 0.22f * presence_erb_loss + 0.35f * presence_missing_loss + 0.40f * hf_harsh_loss + 0.40f * hf_missing_loss
        + S.s_f[28];

    const float spec_rough = (S.s_i[13] > 0) ? (S.s_f[15] / (float)S.s_i[13] + 0.65f * S.s_f[16]) : 0.0f;
    float amp_rough = 0.0f;
    {
        const int r_end_raw = (last_aud_f > gate_f) ? last_aud_f : gate_f;
        const int r_end = (r_end_raw < n_frames) ? r_end_raw : n_frames;
        const int rough_s0 = (r_end >= 3) ? 1 : 0;
        const int r_s0 = (r_end > rough_s0 + 1) ? rough_s0 : 0;
        if (r_end > r_s0 + 2) {
            const int nd = r_end - 1 - r_s0;
            float mean_d = 0.0f;
            for (int f = r_s0; f < r_end - 1; ++f) mean_d += (S.s_norm_rms[f + 1] - S.s_norm_rms[f]);
            mean_d /= (float)nd;
            float var = 0.0f;
            for (int f = r_s0; f < r_end - 1; ++f) {
                const float d = (S.s_norm_rms[f + 1] - S.s_norm_rms[f]) - mean_d;
                var += d * d;
            }
            amp_rough = sqrtf(var / (float)nd);
        }
    }
    const float spec_rd = fmaxf(spec_rough - rf->spec_roughness * 1.12f - 0.012f, 0.0f);
    const float amp_rd = fmaxf(amp_rough - rf->amp_roughness * 1.12f - 0.008f, 0.0f);
    const float amp_def = (rf->amp_roughness > 0.03f) ? fmaxf(rf->amp_roughness * 0.75f - amp_rough, 0.0f) : 0.0f;
    sample_loss += 1.5f * spec_rd + 16.0f * spec_rd * spec_rd
        + 1.5f * amp_rd + 16.0f * amp_rd * amp_rd
        + 1.5f * amp_def + 12.0f * amp_def * amp_def;

    const float am_fast = S.s_f[25];
    const float am_ex = fmaxf(am_fast - rf->am_mod_fast * 1.15f - 0.015f, 0.0f);
    const float am_def = (rf->am_mod_fast > 0.04f) ? fmaxf(rf->am_mod_fast * 0.80f - am_fast, 0.0f) : 0.0f;
    sample_loss += 0.75f * am_ex + 6.5f * am_ex * am_ex + 1.8f * am_def + 10.0f * am_def * am_def;

    const float am_slow = S.s_f[31];
    const float am_slow_ex = fmaxf(am_slow - rf->am_mod_slow * 1.15f - 0.015f, 0.0f);
    const float am_slow_def = fmaxf(rf->am_mod_slow * 0.80f - am_slow - 0.012f, 0.0f);
    sample_loss += 0.70f * am_slow_ex + 5.0f * am_slow_ex * am_slow_ex
        + 1.10f * am_slow_def + 7.5f * am_slow_def * am_slow_def;

    // Sub-rumble & interharm
    float sub_rumble = 0.0f, interharm = 0.0f, interharm_pk = 0.0f;
    if (m->has_sub != 0 || m->has_inter != 0) {
        float ss = 0.0f, si = 0.0f; int ac = 0;
        const int aud_end = (last_aud_f < n_frames) ? last_aud_f : n_frames;
        for (int f = att_end; f < aud_end; ++f) {
            if (S.s_norm_rms[f] >= 0.04f) { ss += S.s_sub_ratio[f]; si += S.s_inter_ratio[f]; ac++; }
        }
        if (ac == 0 && sust_s1 > sust_s0) {
            for (int f = sust_s0; f < sust_s1; ++f) { ss += S.s_sub_ratio[f]; si += S.s_inter_ratio[f]; ac++; }
        }
        if (ac > 0) { sub_rumble = ss / (float)ac; interharm = si / (float)ac; }
        if (m->has_inter != 0) {
            interharm_pk = (S.s_i[18] > 0) ? (S.s_f[29] / (float)S.s_i[18])
                : ((S.s_i[19] > 0) ? (S.s_f[30] / (float)S.s_i[19]) : 0.0f);
        }
    }
    const float sub_ex = fmaxf(sub_rumble - rf->sub_rumble - 0.008f, 0.0f);
    const float int_ex = fmaxf(interharm - rf->interharm_ratio - 0.020f, 0.0f);
    const float int_def = fmaxf(rf->interharm_ratio - interharm - 0.025f, 0.0f);
    const float ipeak_ex = fmaxf(interharm_pk - rf->interharm_peak - 0.06f, 0.0f);
    sample_loss += 1.2f * sub_ex + 8.0f * sub_ex * sub_ex
        + 0.85f * int_ex + 4.5f * int_ex * int_ex
        + 0.45f * int_def + 2.0f * int_def * int_def
        + 0.65f * ipeak_ex + 2.4f * ipeak_ex * ipeak_ex;

    // Flatness & Crest
    const float ef = (S.s_i[11] > 0) ? (S.s_f[10] / (float)S.s_i[11]) : 0.0f;
    const float ec = (S.s_i[11] > 0) ? (S.s_f[11] / (float)S.s_i[11]) : 0.0f;
    const float sf = (S.s_i[12] > 0) ? (S.s_f[12] / (float)S.s_i[12]) : ef;
    const float sc = (S.s_i[12] > 0) ? (S.s_f[13] / (float)S.s_i[12]) : ec;
    const float ebf = (S.s_i[14] > 0) ? (S.s_f[26] / (float)S.s_i[14]) : 0.0f;
    const float sbf = (S.s_i[15] > 0) ? (S.s_f[27] / (float)S.s_i[15]) : ebf;
    const float ef_ex = fmaxf(fabsf(ef - rf->early_flatness) - 0.08f, 0.0f);
    const float sf_ex = fmaxf(fabsf(sf - rf->sust_flatness) - 0.08f, 0.0f);
    const float eb_ex = fmaxf(fabsf(ebf - rf->early_band_flatness) - 0.04f, 0.0f);
    const float sb_ex = fmaxf(fabsf(sbf - rf->sust_band_flatness) - 0.04f, 0.0f);
    const float ec_ex = fmaxf(fabsf(ec - rf->early_crest) - 0.10f, 0.0f);
    const float sc_ex = fmaxf(fabsf(sc - rf->sust_crest) - 0.10f, 0.0f);
    float acf_term = 0.0f;
    if (!fast_f1_loss) {
        // Match CPU features.rs / resid_fp_extract_features_batch: empty early or sustain windows independently return 0.0f.
        const float wk_early_acf = (S.s_early_pow_cnt > 0) ? S.s_early_acf_wk : 0.0f;
        const float wk_sust_acf = (S.s_i[10] > 0) ? S.s_sust_acf_wk : 0.0f;
        const float early_acf_ex = fmaxf(fabsf(wk_early_acf - rf->early_acf) - 0.12f, 0.0f);
        const float sust_acf_ex  = fmaxf(fabsf(wk_sust_acf - rf->sust_acf) - 0.12f, 0.0f);
        const float tonal_w = fminf(fmaxf((rf->tonal_strength - 0.25f) / 0.45f, 0.0f), 1.0f);
        float tonal_early_acf_pen = 0.0f;
        if (rf->early_acf > 0.0f || wk_early_acf > 0.0f) {
            const float early_acf_def = fmaxf((rf->early_acf - wk_early_acf) - 0.14f, 0.0f);
            tonal_early_acf_pen = tonal_w * (1.2f * early_acf_def + 4.5f * early_acf_def * early_acf_def);
        }
        float tonal_sust_acf_pen = 0.0f;
        if (rf->sust_acf > 0.0f || wk_sust_acf > 0.0f) {
            const float sust_acf_def = fmaxf((rf->sust_acf - wk_sust_acf) - 0.14f, 0.0f);
            tonal_sust_acf_pen = tonal_w * (1.2f * sust_acf_def + 4.5f * sust_acf_def * sust_acf_def);
        }
        acf_term = 2.5f * (early_acf_ex * early_acf_ex + sust_acf_ex * sust_acf_ex)
            + 0.45f * (early_acf_ex + sust_acf_ex)
            + tonal_early_acf_pen
            + tonal_sust_acf_pen;
    }
    sample_loss += 2.8f * (ef_ex * ef_ex + sf_ex * sf_ex)
        + 0.25f * (ef_ex + sf_ex)
        + 0.65f * (eb_ex + sb_ex)
        + 2.8f * (eb_ex * eb_ex + sb_ex * sb_ex)
        + 1.2f * (ec_ex * ec_ex + sc_ex * sc_ex)
        + acf_term;

    // Chroma
    float rcn2 = 0.0f, cdot = 0.0f;
    for (int i = 0; i < 12; ++i) {
        const float rc = __ldg(&rf->chroma_vec[i]);
        rcn2 += rc * rc;
        cdot += rc * S.s_chroma[i];
    }
    if (rcn2 > 0.25f) {
        const float cd = fminf(fmaxf(1.0f - cdot, 0.0f), 1.0f);
        sample_loss += 0.85f * cd + 1.15f * cd * cd;
    }

    // Centroid
    float att_c = 0.0f;
    for (int f = 0; f < att_end; ++f) att_c += S.s_centroid_oct[f];
    att_c /= (float)att_end;
    float sust_c = att_c;
    if (early_end > att_end) {
        float s = 0.0f;
        for (int f = att_end; f < early_end; ++f) s += S.s_centroid_oct[f];
        sust_c = s / (float)(early_end - att_end);
    }
    if (gate_f > sust_start) {
        float num = 0.0f, den = 0.0f;
        for (int f = sust_start; f < gate_f; ++f) {
            if (S.s_norm_rms[f] >= 0.03f) {
                const float w = fmaxf(S.s_norm_rms[f] * S.s_norm_rms[f], 1e-8f);
                num += S.s_centroid_oct[f] * w;
                den += w;
            }
        }
        if (den > 0.0f) sust_c = num / den;
    }
    const float sc_d = (rf->sust_centroid - sust_c) / 1.8f;
    const float ac_d = (rf->att_centroid - att_c) / 1.8f;
    const float cd_d = (rf->centroid_drop - (att_c - sust_c)) / 1.5f;
    sample_loss += 0.14f * sc_d * sc_d + 0.10f * ac_d * ac_d + 0.06f * cd_d * cd_d;

    // Spectral smoothness guard
    const float sj_ex = fmaxf(S.s_f[17] - rf->max_interior_spec_jump - 0.05f, 0.0f);
    const float hfb_ex = fmaxf(S.s_f[18] - rf->max_interior_hf_erb_burst - 0.020f, 0.0f);
    const float flb_ex = fmaxf(S.s_f[21] - rf->max_interior_full_erb_burst - 0.025f, 0.0f);
    const float upj_ex = fmaxf(S.s_f[22] - rf->max_interior_up_erb_jump - 0.04f, 0.0f);
    const float dct_ex = fmaxf(S.s_f[23] - rf->max_interior_dc_thump - 0.015f, 0.0f);
    const float dc_off_ex = fmaxf(S.s_max_dc_off - rf->max_dc_offset - 0.12f, 0.0f);
    const float en_ex  = fmaxf(S.s_f[24] - rf->max_interior_erb_notch - 0.025f, 0.0f);
    float max_rms_dropout = 0.0f;
    {
        const int gate_end = (gate_f < n_frames) ? gate_f : n_frames;
        for (int i = 2; i < gate_end; ++i) {
            if (i + 1 < gate_end) {
                const float b1 = fminf(S.s_norm_rms[i - 1], S.s_norm_rms[i + 1]);
                if (b1 >= 0.12f && b1 > S.s_norm_rms[i]) {
                    const float dip = b1 - S.s_norm_rms[i];
                    const float df = fminf(fmaxf(dip / b1, 0.0f), 1.0f);
                    const float sc = dip * df * df;
                    if (sc > max_rms_dropout) max_rms_dropout = sc;
                }
            }
            if (i + 2 < gate_end) {
                const float b2 = fminf(S.s_norm_rms[i - 1], S.s_norm_rms[i + 2]);
                const float c2 = fmaxf(S.s_norm_rms[i], S.s_norm_rms[i + 1]);
                if (b2 >= 0.12f && b2 > c2) {
                    const float dip = b2 - c2;
                    const float df = fminf(fmaxf(dip / b2, 0.0f), 1.0f);
                    const float sc = dip * df * df;
                    if (sc > max_rms_dropout) max_rms_dropout = sc;
                }
            }
        }
    }
    const float rd_ex = fmaxf(max_rms_dropout - rf->max_interior_rms_dropout - 0.04f, 0.0f);
    const float rd_scale = 0.35f + 0.65f * fminf(fmaxf((rf->tonal_strength - 0.15f) / 0.20f, 0.0f), 1.0f);
    sample_loss += 2.4f * sj_ex + 3.0f * hfb_ex + 3.2f * flb_ex
        + 4.5f * upj_ex + 8.0f * upj_ex * upj_ex
        + 4.5f * en_ex + 8.0f * en_ex * en_ex + 8.0f * dct_ex
        + 2.5f * dc_off_ex + 10.0f * dc_off_ex * dc_off_ex
        + (5.0f * rd_ex + 14.0f * rd_ex * rd_ex) * rd_scale;

    return sample_loss * dur_weight;
}

extern "C" __global__ __launch_bounds__(256, 2) void resid_fp_mix_stft_loss_batch(
    const float2* __restrict__ lib_stft,
    const float* __restrict__ lib_raw_stats,   // [n_lib * 2]
    const float2* __restrict__ fixed_stft,
    const float* __restrict__ fixed_raw_stats, // [n_fixed * 2]
    const GpuAudioFeatures* __restrict__ ref_feats,
    const FeatureMasksGpu* __restrict__ masks_arr,
    const MixStftSpecGpu* __restrict__ specs,
    float* __restrict__ out_note_losses,
    float* __restrict__ out_note_weights,
    int32_t n_jobs,
    int32_t max_frames,
    int32_t stft_bins_stride
) {
    const int j = (int)blockIdx.x;
    if (j >= n_jobs) return;
    const int tid = (int)threadIdx.x;
    const int bdim = (int)blockDim.x;

    const MixStftSpecGpu* __restrict__ sp = &specs[j];
    const FeatureMasksGpu* __restrict__ m = &masks_arr[sp->mask_idx];
    const GpuAudioFeatures* __restrict__ rf = &ref_feats[sp->ref_idx];
    const int n_bins = m->n_bins;
    const int m_main = m->m_main;
    const int win_len = m->win_len;
    const int n_frames = (rf->n_frames < max_frames) ? rf->n_frames : max_frames;

    if (n_frames < 2) {
        if (tid == 0) { out_note_losses[j] = 0.0f; out_note_weights[j] = 0.0f; }
        return;
    }

    __shared__ StftEvalSmem S;

    const float2* __restrict__ l_base = lib_stft + ((size_t)sp->lib_idx * (size_t)max_frames) * (size_t)stft_bins_stride;
    const float2* __restrict__ f_base = fixed_stft + ((size_t)sp->fixed_idx * (size_t)max_frames) * (size_t)stft_bins_stride;
    const float inv_g2 = sp->inv_gain * sp->inv_gain;
    const float lg = sp->layer_gain;
    const float parseval_norm = 1.0f / fmaxf((float)m_main * 0.375f * (float)win_len, 1.0f);

    // Pass 1: exact Parseval frame RMS on mixed spectrum (1 warp per frame)
    float l_mean_sq = 0.0f;
    {
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        for (int f = warp; f < n_frames; f += n_warps) {
            const float2* __restrict__ lp = l_base + (size_t)f * (size_t)stft_bins_stride;
            const float2* __restrict__ fp = f_base + (size_t)f * (size_t)stft_bins_stride;
            float p_sum = 0.0f;
            for (int k = lane; k < n_bins; k += 32) {
                const float2 zv = __ldg(&fp[k]);
                const float2 lv = __ldg(&lp[k]);
                const float dx = zv.x + lg * lv.x;
                const float dy = zv.y + lg * lv.y;
                const float p = (dx * dx + dy * dy) * inv_g2;
                p_sum += (k == 0 || k == n_bins - 1) ? p : (2.0f * p);
            }
            const float sum_p = warp_reduce_sum(p_sum);
            if (lane == 0) {
                const float ms = sum_p * parseval_norm;
                S.s_rms_env[f] = sqrtf(ms + 1e-8f);
                l_mean_sq += ms;
            }
        }
    }
    const float sum_frame_ms = block_reduce_sum(l_mean_sq, S.s_red, tid, bdim);

    stft_eval_init_schedule(S, m, rf, n_frames, sp->gate_sec, tid, bdim);

    // Pass 2: stream mixed power spectrum per frame into S.s_pow and reduce features
    const bool fast_f1 = (sp->flags & 0x01u) != 0u;
    for (int f = 0; f < n_frames; ++f) {
        const float2* __restrict__ lp = l_base + (size_t)f * (size_t)stft_bins_stride;
        const float2* __restrict__ fp = f_base + (size_t)f * (size_t)stft_bins_stride;
        for (int k = tid; k < n_bins; k += bdim) {
            const float2 zv = __ldg(&fp[k]);
            const float2 lv = __ldg(&lp[k]);
            const float dx = zv.x + lg * lv.x;
            const float dy = zv.y + lg * lv.y;
            S.s_pow[k] = (dx * dx + dy * dy) * inv_g2;
        }
        __syncthreads();
        stft_eval_process_frame(S, m, rf, f, n_frames, fast_f1, tid, bdim);
    }

    const float fixed_pk_raw = __ldg(&fixed_raw_stats[sp->fixed_idx * 2 + 1]);
    const float layer_pk_raw = __ldg(&lib_raw_stats[sp->lib_idx * 2 + 1]);
    const float peak_unnorm = (fixed_pk_raw + lg * layer_pk_raw) * sp->inv_gain;
    const float peak_scale = (peak_unnorm > 1.0f) ? (1.0f / peak_unnorm) : 1.0f;
    const float cand_raw_rms = sqrtf(sum_frame_ms / (float)n_frames) * peak_scale;
    const float cand_raw_peak = fmaxf(peak_unnorm, sp->pre_norm_raw_peak);
    const float cand_env_peak = fmaxf(sp->fixed_peak, sp->layer_peak);

    const float w_loss = stft_eval_finalize_loss(
        S, m, rf, n_frames, cand_raw_rms, cand_raw_peak, cand_env_peak,
        sp->vel_dyn, sp->brightness, sp->static_pitch_loss,
        sp->genome_ad, sp->genome_gatetimer, sp->multispeed, fast_f1, tid, bdim
    );
    if (tid == 0) {
        const int32_t r_gf = rf->gate_frames;
        out_note_losses[j] = w_loss;
        out_note_weights[j] = sqrtf(fminf(fmaxf((float)r_gf / 25.0f, 0.4f), 3.0f));
    }
}

extern "C" __global__ __launch_bounds__(256, 2) void resid_fp_analytic_filter_loss_batch(
    const float2* __restrict__ dry_stft,
    const float* __restrict__ dry_raw_stats,   // [n_dry * 2]
    const uint8_t* __restrict__ filt_cut,      // [n_filt * filt_frame_stride]
    const uint8_t* __restrict__ filt_res,      // [n_filt * filt_frame_stride]
    const uint8_t* __restrict__ filt_fmode,    // [n_filt * filt_frame_stride]
    const GpuAudioFeatures* __restrict__ ref_feats,
    const FeatureMasksGpu* __restrict__ masks_arr,
    const AnalyticFilterJobGpu* __restrict__ jobs,
    float* __restrict__ out_note_losses,
    float* __restrict__ out_note_weights,
    int32_t n_jobs,
    int32_t max_frames,
    int32_t stft_bins_stride,
    int32_t filt_frame_stride
) {
    const int j = (int)blockIdx.x;
    if (j >= n_jobs) return;
    const int tid = (int)threadIdx.x;
    const int bdim = (int)blockDim.x;

    const AnalyticFilterJobGpu job = jobs[j];
    const FeatureMasksGpu* __restrict__ m = &masks_arr[job.mask_idx];
    const GpuAudioFeatures* __restrict__ rf = &ref_feats[job.ref_idx];
    const int n_bins = m->n_bins;
    const int m_main = m->m_main;
    const int win_len = m->win_len;
    const int n_frames = (rf->n_frames < max_frames) ? rf->n_frames : max_frames;

    if (n_frames < 2) {
        if (tid == 0) { out_note_losses[j] = 0.0f; out_note_weights[j] = 0.0f; }
        return;
    }

    __shared__ StftEvalSmem S;

    const float2* __restrict__ d_base = dry_stft + ((size_t)job.dry_idx * (size_t)max_frames) * (size_t)stft_bins_stride;
    const size_t filt_off = (size_t)job.filt_idx * (size_t)filt_frame_stride;
    const uint8_t* __restrict__ f_cut_p = filt_cut + filt_off;
    const uint8_t* __restrict__ f_res_p = filt_res + filt_off;
    const uint8_t* __restrict__ f_mod_p = filt_fmode + filt_off;

    const bool apply_extfilt = (job.flags & 0x02u) != 0u;
    const bool peak_norm = (job.flags & 0x04u) != 0u;
    const bool fast_f1 = (job.flags & 0x01u) != 0u;

    const float inv_fclk = 1.0f / (float)(RESID_PAL_CLOCK_HZ * 0.5);
    const float two_pi_inv_fclk = 2.0f * 3.14159265358979323846f * inv_fclk;
    const float w_lp = RESID_EXT_PASS_FREQ * two_pi_inv_fclk;
    const float w_hp = 100.0f * inv_fclk;
    const float w_lp2 = w_lp * w_lp;
    const float om_lp = 1.0f - w_lp;
    const float om_hp = 1.0f - w_hp;
    const float parseval_norm = 1.0f / fmaxf((float)m_main * 0.375f * (float)win_len, 1.0f);

    auto eval_h2 = [&](int f, int k) -> float {
        const int ff = (f < job.n_filt_frames) ? f : (job.n_filt_frames - 1);
        const uint8_t cut = __ldg(&f_cut_p[ff]);
        const uint8_t res = __ldg(&f_res_p[ff]);
        const uint8_t fmode = __ldg(&f_mod_p[ff]);
        const float omega = __ldg(&m->freqs[k]) * two_pi_inv_fclk;
        float sin_w, cos_w;
        __sincosf(omega, &sin_w, &cos_w);

        float h_ext2 = 1.0f;
        if (apply_extfilt) {
            const float dl_x = cos_w - om_lp;
            const float dh_x = cos_w - om_hp;
            const float sin2 = sin_w * sin_w;
            const float h_lp2 = w_lp2 / fmaxf(dl_x * dl_x + sin2, 1e-24f);
            const float h_hp2 = fmaxf(2.0f * (1.0f - cos_w), 0.0f) / fmaxf(dh_x * dh_x + sin2, 1e-24f);
            h_ext2 = h_lp2 * h_hp2;
        }
        if ((fmode & 0x80u) == 0u || (fmode & 0x01u) == 0u) return h_ext2;

        const uint32_t mode = (uint32_t)((fmode >> 4) & 0x07u);
        if (mode == 0u) return 0.0f;

        const float fc11 = (float)((uint32_t)cut << 3);
        const float freq_hz = 5.5f * fc11 + 20.0f;
        const float w0 = freq_hz * two_pi_inv_fclk;
        const float w0_2 = w0 * w0;
        const float inv_q = 1.0f / (0.707f + (float)(res & 0x0Fu) / 15.0f);

        const float dx = cos_w - 1.0f;
        const float dy = sin_w;
        const float d2x = dx * dx - dy * dy;
        const float d2y = 2.0f * dx * dy;
        const float denx = d2x + inv_q * w0 * dx + w0_2;
        const float deny = d2y + inv_q * w0 * dy;
        float numx = 0.0f, numy = 0.0f;
        if (mode & 1u) { numx += w0_2; }
        if (mode & 2u) { numx += w0 * dx; numy += w0 * dy; }
        if (mode & 4u) { numx += d2x; numy += d2y; }
        const float h_svf2 = (numx * numx + numy * numy) / fmaxf(denx * denx + deny * deny, 1e-24f);
        return h_svf2 * h_ext2;
    };

    // Pass 1: exact Parseval frame RMS under analytic filter response (1 warp per frame)
    float l_mean_sq = 0.0f;
    {
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        for (int f = warp; f < n_frames; f += n_warps) {
            const float2* __restrict__ dp = d_base + (size_t)f * (size_t)stft_bins_stride;
            float p_sum = 0.0f;
            for (int k = lane; k < n_bins; k += 32) {
                const float2 zv = __ldg(&dp[k]);
                const float pd = zv.x * zv.x + zv.y * zv.y;
                const float pf = pd * eval_h2(f, k);
                p_sum += ((k == 0 || k == n_bins - 1) ? 1.0f : 2.0f) * pf;
            }
            const float sum_p = warp_reduce_sum(p_sum);
            if (lane == 0) {
                const float ms = sum_p * parseval_norm;
                S.s_rms_env[f] = sqrtf(ms + 1e-8f);
                l_mean_sq += ms;
            }
        }
    }
    const float sum_frame_ms = block_reduce_sum(l_mean_sq, S.s_red, tid, bdim);

    stft_eval_init_schedule(S, m, rf, n_frames, job.gate_sec, tid, bdim);

    // Pass 2: compute filtered bin powers into S.s_pow and reduce features
    for (int f = 0; f < n_frames; ++f) {
        const float2* __restrict__ dp = d_base + (size_t)f * (size_t)stft_bins_stride;
        for (int k = tid; k < n_bins; k += bdim) {
            const float2 zv = __ldg(&dp[k]);
            S.s_pow[k] = (zv.x * zv.x + zv.y * zv.y) * eval_h2(f, k);
        }
        __syncthreads();
        stft_eval_process_frame(S, m, rf, f, n_frames, fast_f1, tid, bdim);
    }

    float max_flt_rms = 0.0f;
    if (tid == 0) {
        for (int f = 0; f < n_frames; ++f) {
            if (S.s_rms_env[f] > max_flt_rms) max_flt_rms = S.s_rms_env[f];
        }
    }
    const float dry_rms = __ldg(&dry_raw_stats[job.dry_idx * 2 + 0]);
    const float dry_pk = __ldg(&dry_raw_stats[job.dry_idx * 2 + 1]);
    const float raw_rms_filt = sqrtf(sum_frame_ms / (float)n_frames);
    const float rms_ratio = raw_rms_filt / fmaxf(dry_rms, 1e-6f);
    const float raw_pk_est = fmaxf(dry_pk * rms_ratio, max_flt_rms * 1.41421356f);
    const float cand_raw_rms = (peak_norm && raw_pk_est > 1.0f) ? (raw_rms_filt / raw_pk_est) : raw_rms_filt;
    const float cand_raw_peak = raw_pk_est;

    const float w_loss = stft_eval_finalize_loss(
        S, m, rf, n_frames, cand_raw_rms, cand_raw_peak, job.env_peak,
        job.vel_dyn, job.brightness, job.static_pitch_loss,
        job.genome_ad, job.genome_gatetimer, job.multispeed, fast_f1, tid, bdim
    );
    if (tid == 0) {
        const int32_t r_gf = rf->gate_frames;
        out_note_losses[j] = w_loss;
        out_note_weights[j] = sqrtf(fminf(fmaxf((float)r_gf / 25.0f, 0.4f), 3.0f));
    }
}

// ============================================================================
// Phase 5B: GPU Drum Feature + Loss Kernel (1 block = 256 threads per drum)
// Uses N/2 half-size real-FFT packing (fft_len <= 8192 inside 32.7 KB SMEM!)
// ============================================================================

__device__ __noinline__ void drum_hann_fft_pow(
    const float* __restrict__ wav,
    int n_samples,
    int i0,
    int copy_len,
    int fft_len,
    float inv_peak,
    float2* s_fft,
    int tid,
    int bdim
) {
    const int M = fft_len >> 1; // <= 4096
    const float w_denom = (copy_len > 1) ? (float)(copy_len - 1) : 1.0f;
    const float two_pi_w = 2.0f * 3.14159265358979323846f / w_denom;
    for (int m = tid; m < M; m += bdim) {
        const int idx0 = m << 1;
        const int idx1 = idx0 + 1;
        float x0 = 0.0f, x1 = 0.0f;
        if (idx0 < copy_len && (i0 + idx0) < n_samples) {
            const float w0 = (copy_len == 1) ? 1.0f : (0.5f - 0.5f * __cosf(two_pi_w * (float)idx0));
            x0 = __ldg(&wav[i0 + idx0]) * inv_peak * w0;
        }
        if (idx1 < copy_len && (i0 + idx1) < n_samples) {
            const float w1 = (copy_len == 1) ? 1.0f : (0.5f - 0.5f * __cosf(two_pi_w * (float)idx1));
            x1 = __ldg(&wav[i0 + idx1]) * inv_peak * w1;
        }
        s_fft[m] = c_make(x0, x1);
    }
    __syncthreads();

    smem_fft_radix2(s_fft, M, +1, tid, bdim);

    // Unpack exact real N-point |X[0..M]|^2 into s_pow = (float*)s_fft via 9-slot register buffer
    const int half_m = M >> 1; // <= 2048; max iters for bdim=256 is 9
    const float two_pi_n = -2.0f * 3.14159265358979323846f / (float)fft_len;
    float p_lo[9];
    float p_hi[9];
    for (int it = 0; it < 9; ++it) {
        const int k = tid + it * bdim;
        if (k <= half_m) {
            if (k == 0) {
                const float2 z0 = s_fft[0];
                const float d0 = z0.x + z0.y;
                const float dn = z0.x - z0.y;
                p_lo[it] = d0 * d0;
                p_hi[it] = dn * dn;
            } else if (k == half_m) {
                const float2 zh = s_fft[half_m];
                p_lo[it] = zh.x * zh.x + zh.y * zh.y;
                p_hi[it] = p_lo[it];
            } else {
                const float2 a = s_fft[k];
                const float2 b = s_fft[M - k];
                const float e_re = 0.5f * (a.x + b.x);
                const float e_im = 0.5f * (a.y - b.y);
                const float o_re = 0.5f * (a.y + b.y);
                const float o_im = 0.5f * (b.x - a.x);
                float sw, cw;
                __sincosf(two_pi_n * (float)k, &sw, &cw);
                const float wo_re = cw * o_re - sw * o_im;
                const float wo_im = cw * o_im + sw * o_re;
                const float xk_re = e_re + wo_re, xk_im = e_im + wo_im;
                const float xm_re = e_re - wo_re, xm_im = e_im - wo_im;
                p_lo[it] = xk_re * xk_re + xk_im * xk_im;
                p_hi[it] = xm_re * xm_re + xm_im * xm_im;
            }
        }
    }
    __syncthreads();

    float* s_pow = (float*)s_fft;
    for (int it = 0; it < 9; ++it) {
        const int k = tid + it * bdim;
        if (k <= half_m) {
            if (k == 0) {
                s_pow[0] = p_lo[it];
                s_pow[M] = p_hi[it];
            } else if (k == half_m) {
                s_pow[half_m] = p_lo[it];
            } else {
                s_pow[k] = p_lo[it];
                s_pow[M - k] = p_hi[it];
            }
        }
    }
    __syncthreads();
}

__device__ __noinline__ void drum_eval_window_stats(
    const float* __restrict__ wav,
    int n_samples,
    float inv_peak,
    const DrumFftConfigGpu* __restrict__ cfg,
    float2* s_fft,
    float* s_red,
    float* out_erb24,
    float* out_centroid,
    float* out_flatness,
    float* out_crest,
    int tid,
    int bdim
) {
    drum_hann_fft_pow(wav, n_samples, cfg->i0, cfg->copy_len, cfg->fft_len, inv_peak, s_fft, tid, bdim);
    const float* s_pow = (const float*)s_fft;

    if (tid < 32) {
        float db_v = -100.0f;
        if (tid < 24) {
            const int b0 = cfg->erb_b0[tid];
            const int b1 = cfg->erb_b1[tid];
            float ee = 0.0f;
            if (b1 > b0) {
                float sp = 0.0f;
                for (int b = b0; b < b1; ++b) sp += s_pow[b];
                ee = sp / (float)(b1 - b0);
            }
            db_v = 10.0f * log10f(ee + 1e-10f);
        }
        float max_db = db_v;
        #pragma unroll
        for (int off = 16; off > 0; off >>= 1) {
            max_db = fmaxf(max_db, __shfl_xor_sync(0xFFFFFFFFu, max_db, off));
        }
        if (tid < 24) {
            out_erb24[tid] = fminf(fmaxf(db_v - max_db, -48.0f), 0.0f);
        }
    }

    const int b30_0 = cfg->b_30_0, b30_1 = cfg->b_30_1;
    float l_tot = 0.0f, l_bp = 0.0f, l_pmax = 0.0f;
    for (int b = b30_0 + tid; b < b30_1; b += bdim) {
        const float pv = s_pow[b] + 1e-12f;
        if (pv > l_pmax) l_pmax = pv;
        l_tot += pv;
        l_bp += (float)b * pv;
    }
    float tot_p, sum_bp, p_max;
    block_reduce_sum2_max1(l_tot, l_bp, l_pmax, s_red, tid, bdim, &tot_p, &sum_bp, &p_max);

    const float thresh = fmaxf(p_max * 1e-3f, 1e-12f);
    float l_log = 0.0f, l_lin = 0.0f, l_act = 0.0f;
    for (int b = b30_0 + tid; b < b30_1; b += bdim) {
        const float pv = s_pow[b] + 1e-12f;
        if (pv >= thresh) {
            l_log += logf(pv);
            l_lin += pv;
            l_act += 1.0f;
        }
    }
    float sum_log, sum_lin, act_cnt_f;
    {
        float dum_max;
        block_reduce_sum2_max1(l_log, l_lin, 0.0f, s_red, tid, bdim, &sum_log, &sum_lin, &dum_max);
        act_cnt_f = block_reduce_sum(l_act, s_red, tid, bdim);
    }

    const int mh0 = cfg->b_mh_0, mh1 = cfg->b_mh_1;
    const int mh_cnt = (mh1 > mh0) ? (mh1 - mh0) : 0;
    float mh_sum = 0.0f, mh_max = 0.0f;
    if (mh_cnt >= 4) {
        float l_ms = 0.0f, l_mm = 0.0f;
        for (int b = mh0 + tid; b < mh1; b += bdim) {
            const float rp = s_pow[b];
            if (rp > l_mm) l_mm = rp;
            l_ms += rp;
        }
        float dum_s;
        block_reduce_sum2_max1(l_ms, 0.0f, l_mm, s_red, tid, bdim, &mh_sum, &dum_s, &mh_max);
    }

    if (tid == 0) {
        *out_centroid = (sum_bp * cfg->df) / fmaxf(tot_p, 1e-12f);
        if ((int)act_cnt_f >= 4) {
            const float gmean = expf(sum_log / act_cnt_f);
            const float amean = fmaxf(sum_lin / act_cnt_f, 1e-12f);
            *out_flatness = fminf(fmaxf(gmean / amean, 0.0f), 1.0f);
        } else {
            *out_flatness = 0.0f;
        }
        if (mh_cnt >= 4 && mh_sum > 1e-12f) {
            const float mh_mean = mh_sum / (float)mh_cnt;
            *out_crest = log10f(fmaxf(mh_max / fmaxf(mh_mean, 1e-12f), 1.0f));
        } else {
            *out_crest = 0.0f;
        }
    }
    __syncthreads();
}

__device__ __noinline__ float drum_periodic_peak_ratio(
    const float* __restrict__ vals,
    int act_n,
    int b_lo,
    int b_hi,
    float2* __restrict__ fmr_fft,
    float* __restrict__ s_red,
    int tid,
    int bdim
) {
    // Block-parallel FP32 linear detrend + RMS depth (replaces 3 serial tid==0 FP64 loops).
    const float n_f = (float)act_n;
    const float inv_n = 1.0f / n_f;
    const float mean_t = 0.5f * (n_f - 1.0f);
    // Exact closed-form sum of (i - mean_t)^2 = n * (n^2 - 1) / 12.
    const float den = n_f * (n_f * n_f - 1.0f) * (1.0f / 12.0f);

    float l_sy = 0.0f, l_say = 0.0f, l_sty = 0.0f;
    for (int i = tid; i < act_n; i += bdim) {
        const float y = vals[i];
        l_sy += y;
        l_say += fabsf(y);
        l_sty += ((float)i - mean_t) * y;
    }
    float sum_y = 0.0f, sum_ay = 0.0f, sum_ty = 0.0f, d0 = 0.0f, d1 = 0.0f, d2 = 0.0f;
    block_reduce_sum6(l_sy, l_say, l_sty, 0.0f, 0.0f, 0.0f, s_red, tid, bdim, &sum_y, &sum_ay, &sum_ty, &d0, &d1, &d2);
    const float mean_y = sum_y * inv_n;
    const float mean_dc = sum_ay * inv_n;
    const float slope = (den > 1e-12f) ? (sum_ty / den) : 0.0f;
    const float intercept = mean_y - slope * mean_t;

    float l_det2 = 0.0f;
    if (tid < act_n) {
        const float det = vals[tid] - (intercept + slope * (float)tid);
        l_det2 = det * det;
    }
    const float sum_det2 = block_reduce_sum(l_det2, s_red, tid, bdim);
    const float depth = fminf(fmaxf(sqrtf(sum_det2 * inv_n) / (mean_dc + 0.05f), 0.0f), 1.0f);
    if (depth <= 0.0f) return 0.0f;

    if (tid < act_n) {
        const float det = vals[tid] - (intercept + slope * (float)tid);
        const float w = 0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)tid / (float)(act_n - 1));
        fmr_fft[tid] = c_make(det * w, 0.0f);
    } else if (tid < 256) {
        fmr_fft[tid] = c_make(0.0f, 0.0f);
    }
    __syncthreads();
    smem_fft_radix2(fmr_fft, 256, +1, tid, bdim);

    float l_tot = 0.0f, l_max = 0.0f;
    if (tid >= 1 && tid <= 127) {
        const float2 c = fmr_fft[tid];
        const float p = c.x * c.x + c.y * c.y;
        l_tot = p;
        if (tid >= b_lo && tid <= b_hi) {
            l_max = p;
        }
    }
    float tot_p = 0.0f, dum0 = 0.0f, max_band_p = 0.0f;
    block_reduce_sum2_max1(l_tot, 0.0f, l_max, s_red, tid, bdim, &tot_p, &dum0, &max_band_p);
    if (tid == 0 && tot_p >= 1e-12f) {
        return fminf(fmaxf(sqrtf(max_band_p / tot_p) * depth, 0.0f), 1.0f);
    }
    return 0.0f;
}

__device__ __noinline__ float drum_eval_fine_mod_ring(
    const float* __restrict__ wav,
    int n_samples,
    unsigned int sr,
    float inv_peak,
    float2* __restrict__ smem_tail,
    float* __restrict__ s_red,
    int tid,
    int bdim
) {
    float fine_mod_ring = 0.0f;
    const int start_s = min((int)llrintf(0.030f * (float)sr), n_samples);
    const int end_s   = min((int)llrintf(0.420f * (float)sr), n_samples);
    const int hop2    = max((int)llrintf(0.002f * (float)sr), 16);
    const int n_f     = min((end_s > start_s) ? ((end_s - start_s) / hop2) : 0, 192);
    if (n_f >= 16) {
        float2* fmr_fft = smem_tail;
        float*  fmr_rms = (float*)(smem_tail + 256);
        float*  fmr_hf  = fmr_rms + 192;
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        for (int fi = warp; fi < n_f; fi += n_warps) {
            const int s0 = start_s + fi * hop2;
            const int s1 = min(s0 + hop2, end_s);
            const int len = s1 - s0;
            float sq = 0.0f;
            float dsq = 0.0f;
            if (lane == 0 && len > 0) {
                const float v0 = __ldg(&wav[s0]) * inv_peak;
                sq += v0 * v0;
            }
            for (int k = s0 + 1 + lane; k < s1; k += 32) {
                const float v1 = __ldg(&wav[k]) * inv_peak;
                const float v0 = __ldg(&wav[k - 1]) * inv_peak;
                const float d = v1 - v0;
                sq += v1 * v1;
                dsq += d * d;
            }
            const float sum_sq = warp_reduce_sum(sq);
            const float sum_dsq = warp_reduce_sum(dsq);
            if (lane == 0) {
                fmr_rms[fi] = (len > 0) ? sqrtf(sum_sq / (float)len) : 0.0f;
                fmr_hf[fi]  = (sum_sq > 1e-12f)
                    ? fminf(fmaxf(sum_dsq / (2.0f * sum_sq), 0.0f), 2.0f)
                    : 0.0f;
            }
        }
        __syncthreads();
        if (tid == 0) {
            int act_n = 0;
            for (int i = n_f - 1; i >= 0; --i) {
                if (fmr_rms[i] >= 0.03f) {
                    act_n = i + 1;
                    break;
                }
            }
            s_red[3] = (float)act_n;
        }
        __syncthreads();
        const int act_n = (int)s_red[3];
        if (act_n >= 16) {
            const float fs_hop = (float)sr / (float)hop2;
            const int b_lo = max((int)ceilf(20.0f * 256.0f / fs_hop), 2);
            const int b_hi = min((int)floorf(180.0f * 256.0f / fs_hop), 126);
            const float r_rms = drum_periodic_peak_ratio(fmr_rms, act_n, b_lo, b_hi, fmr_fft, s_red, tid, bdim);
            const float r_hf  = drum_periodic_peak_ratio(fmr_hf,  act_n, b_lo, b_hi, fmr_fft, s_red, tid, bdim);
            if (tid == 0) {
                fine_mod_ring = fmaxf(r_rms, r_hf);
            }
        }
    }
    return fine_mod_ring;
}

__device__ __noinline__ void drum_eval_hf5_chatter(
    const float* __restrict__ wav,
    int n_samples,
    const DrumMasksGpu* __restrict__ dm,
    float inv_peak,
    float2* s_fft,
    float* s_red,
    float* out_hf5,
    float* out_fp20,
    int tid,
    int bdim
) {
    float* hf5_base   = (float*)&s_fft[1024]; // 24,584 B free; cfg[7] fft_len <= 1024 uses s_fft[0..512]
    float* hf5_rms    = hf5_base;                                    // [320]
    float* hf5_act    = hf5_base + RESID_DRUM_MAX_HF5_FRAMES;        // [320]
    float* hf5_fracs  = hf5_base + RESID_DRUM_MAX_HF5_FRAMES * 2;    // [320 * 5 = 1600]
    float* hf5_hfs    = hf5_base + RESID_DRUM_MAX_HF5_FRAMES * 7;    // [320]
    float* hf5_flat     = hf5_base + RESID_DRUM_MAX_HF5_FRAMES * 8;    // [320]
    float* hf5_sorted   = hf5_base + RESID_DRUM_MAX_HF5_FRAMES * 9;    // [320]
    float* hf5_sorted_w = hf5_base + RESID_DRUM_MAX_HF5_FRAMES * 10;   // [320]
    const int n_cf = dm->hf5_n_frames;
    const int hop5 = dm->hop5;

    float hf5_chatter = 0.0f;
    float short_flat_p20 = 0.0f;
    if (n_cf > 7) {
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        float l_maxr = 0.0f;
        for (int fi = warp; fi < n_cf; fi += n_warps) {
            const int s0 = fi * hop5;
            float sq = 0.0f;
            for (int i = lane; i < hop5; i += 32) {
                const float v = __ldg(&wav[s0 + i]) * inv_peak;
                sq += v * v;
            }
            const float sum_sq = warp_reduce_sum(sq);
            if (lane == 0) {
                const float r = sqrtf(sum_sq / (float)hop5 + 1e-12f);
                hf5_rms[fi] = r;
                hf5_act[fi] = 0.0f;
                if (r > l_maxr) l_maxr = r;
            }
        }
        const float max_rms = block_reduce_max(l_maxr, s_red, tid, bdim);
        if (max_rms > 1e-6f) {
            const float act_thresh = 0.08f * max_rms;
            const DrumFftConfigGpu* __restrict__ c7 = &dm->cfg[7];
            float* max_hfs_slot = hf5_base + RESID_DRUM_MAX_HF5_FRAMES * 11;
            if (tid == 0) *max_hfs_slot = 0.0f;
            __syncthreads();
            for (int fi = 6; fi < n_cf; ++fi) {
                if (hf5_rms[fi] <= act_thresh) continue;
                drum_hann_fft_pow(wav, n_samples, fi * hop5, c7->copy_len, c7->fft_len, inv_peak, s_fft, tid, bdim);
                const float* s_pow = (const float*)s_fft;

                float l_all = 0.0f;
                for (int b = 1 + tid; b < c7->n_bins; b += bdim) l_all += s_pow[b];
                const float tot_all = block_reduce_sum(l_all, s_red, tid, bdim);

                float l_hf = 0.0f;
                for (int b = c7->b_chat_hf_0 + tid; b < c7->b_chat_hf_1; b += bdim) l_hf += s_pow[b];
                const float hf_e = block_reduce_sum(l_hf, s_red, tid, bdim);

                const int cf0 = c7->b_chat_flat_0, cf1 = c7->b_chat_flat_1;
                const int flat_cnt = (cf1 > cf0) ? (cf1 - cf0) : 0;
                float l_raw = 0.0f;
                for (int b = cf0 + tid; b < cf1; b += bdim) l_raw += s_pow[b];
                const float raw_sum = block_reduce_sum(l_raw, s_red, tid, bdim);
                float s_lg = 0.0f, s_ln = 0.0f;
                if (flat_cnt >= 4) {
                    const float eps = fmaxf((raw_sum / (float)flat_cnt) * 1e-3f, 1e-12f);
                    float l_lg = 0.0f, l_ln = 0.0f;
                    for (int b = cf0 + tid; b < cf1; b += bdim) {
                        const float pv = s_pow[b] + eps;
                        l_lg += logf(pv);
                        l_ln += pv;
                    }
                    float dum_mx;
                    block_reduce_sum2_max1(l_lg, l_ln, 0.0f, s_red, tid, bdim, &s_lg, &s_ln, &dum_mx);
                }

                if (tid == 0) {
                    float te = 0.0f;
                    for (int bi = 0; bi < 5; ++bi) {
                        const int b0 = c7->chat_b0[bi], b1 = c7->chat_b1[bi];
                        float sb = 0.0f;
                        for (int b = b0; b < b1; ++b) sb += s_pow[b];
                        hf5_fracs[fi * 5 + bi] = sb;
                        te += sb;
                    }
                    const float hf_w = (isfinite(te) && isfinite(tot_all))
                        ? fminf(fmaxf(((te / (tot_all + 1e-12f)) - 0.03f) / 0.05f, 0.0f), 1.0f)
                        : 0.0f;
                    if (hf_w > 0.0f) {
                        hf5_act[fi] = hf_w;
                        const float inv_t = 1.0f / fmaxf(te, 1e-12f);
                        for (int bi = 0; bi < 5; ++bi) hf5_fracs[fi * 5 + bi] *= inv_t;
                        const float hs = sqrtf(hf_e);
                        hf5_hfs[fi] = hs;
                        if (hs > *max_hfs_slot) *max_hfs_slot = hs;
                        if (flat_cnt >= 4) {
                            const float fc = (float)flat_cnt;
                            const float raw_f = expf(s_lg / fc) / fmaxf(s_ln / fc, 1e-12f);
                            hf5_flat[fi] = isfinite(raw_f) ? fminf(fmaxf(raw_f, 0.0f), 1.0f) : 0.0f;
                        } else {
                            hf5_flat[fi] = 0.0f;
                        }
                    }
                }
                __syncthreads();
            }
            if (tid == 0) {
                const float max_hfs = *max_hfs_slot;
                float hf_sum = 0.0f, hf_max = 0.0f, pair_w_sum = 0.0f, total_w = 0.0f;
                int act_cnt = 0;
                for (int fi = 6; fi < n_cf; ++fi) {
                    const float w1 = hf5_act[fi];
                    if (w1 > 0.0f) {
                        const float v = hf5_flat[fi];
                        int j = act_cnt;
                        while (j > 0 && hf5_sorted[j - 1] > v) {
                            hf5_sorted[j] = hf5_sorted[j - 1];
                            hf5_sorted_w[j] = hf5_sorted_w[j - 1];
                            j--;
                        }
                        hf5_sorted[j] = v;
                        hf5_sorted_w[j] = w1;
                        act_cnt++;
                        total_w += w1;
                    }
                    if (fi >= 7 && w1 > 0.0f && hf5_act[fi - 1] > 0.0f) {
                        const float pair_w = fminf(w1, hf5_act[fi - 1]);
                        float flux = 0.0f;
                        for (int bi = 0; bi < 5; ++bi) {
                            flux += fabsf(hf5_fracs[fi * 5 + bi] - hf5_fracs[(fi - 1) * 5 + bi]);
                        }
                        flux *= 0.5f;
                        const float hfj = (max_hfs > 1e-6f) ? (fabsf(hf5_hfs[fi] - hf5_hfs[fi - 1]) / max_hfs) : 0.0f;
                        const float flj = fabsf(hf5_flat[fi] - hf5_flat[fi - 1]);
                        const float hs = 0.50f * flux + 0.35f * hfj + 0.35f * flj;
                        hf_sum += pair_w * hs;
                        const float w_step = pair_w * hs;
                        if (w_step > hf_max) hf_max = w_step;
                        pair_w_sum += pair_w;
                    }
                }
                hf5_chatter = (pair_w_sum > 0.0f) ? (hf_sum / pair_w_sum + hf_max) : 0.0f;
                if (act_cnt >= 4 && total_w > 0.0f) {
                    const float target = 0.20f * total_w;
                    float cum = 0.0f;
                    float out = hf5_sorted[act_cnt - 1];
                    for (int k = 0; k < act_cnt; ++k) {
                        cum += hf5_sorted_w[k];
                        if (cum >= target) {
                            out = hf5_sorted[k];
                            break;
                        }
                    }
                    short_flat_p20 = out;
                } else {
                    short_flat_p20 = 0.0f;
                }
            }
        }
    }
    if (tid == 0) {
        *out_hf5 = hf5_chatter;
        *out_fp20 = short_flat_p20;
    }
}

struct DrumSmem {
    float2 s_fft[4097]; // 32,776 B; chatter arrays overlay s_fft[1024..] safely (chatter fft <= 1024)
    float  s_red[256];
    float  erb_trans[24];
    float  erb_body[24];
    float  erb_tail[24];
    float  fine_spec_db[48];
    float  fine_pow_sum[48];
    float  env_curve[20];
    float  far_tail_curve[6];
    float  band_ratios[3];
    float  f0_curve[8];
    float  centroid_curve[8];
    float  traj_rms[8];
    int32_t traj_s0[8];
    int32_t traj_s1[8];
    float  f[16];
};

__device__ __noinline__ void drum_loss_corr_tid0(
    const DrumRefFeaturesGpu* __restrict__ rf,
    DrumSmem* D_ptr
) {
    const DrumSmem& D = *D_ptr;
    auto pearson_3 = [](const float* a0, const float* b0, int n0,
                        const float* a1, const float* b1, int n1,
                        const float* a2, const float* b2, int n2) -> float {
        float sa = 0.0f, sb = 0.0f;
        const int n = n0 + n1 + n2;
        #pragma unroll 1
        for (int i = 0; i < n0; ++i) { sa += __ldg(&a0[i]); sb += b0[i]; }
        #pragma unroll 1
        for (int i = 0; i < n1; ++i) { sa += __ldg(&a1[i]); sb += b1[i]; }
        #pragma unroll 1
        for (int i = 0; i < n2; ++i) { sa += __ldg(&a2[i]); sb += b2[i]; }
        const float inv_n = 1.0f / (float)n;
        const float ma = sa * inv_n, mb = sb * inv_n;
        float cov = 0.0f, va = 0.0f, vb = 0.0f;
        #pragma unroll 1
        for (int i = 0; i < n0; ++i) { const float da = __ldg(&a0[i]) - ma, db = b0[i] - mb; cov += da*db; va += da*da; vb += db*db; }
        #pragma unroll 1
        for (int i = 0; i < n1; ++i) { const float da = __ldg(&a1[i]) - ma, db = b1[i] - mb; cov += da*db; va += da*da; vb += db*db; }
        #pragma unroll 1
        for (int i = 0; i < n2; ++i) { const float da = __ldg(&a2[i]) - ma, db = b2[i] - mb; cov += da*db; va += da*da; vb += db*db; }
        const float den = sqrtf(va * vb);
        return (den > 1e-6f) ? fminf(fmaxf(cov / den, -1.0f), 1.0f) : 0.0f;
    };
    const float r_erb = pearson_3(rf->erb_trans, D.erb_trans, 24, rf->erb_body, D.erb_body, 24, rf->erb_tail, D.erb_tail, 24);
    const float r_fine = pearson_3(rf->fine_spec_db, D.fine_spec_db, 48, nullptr, nullptr, 0, nullptr, nullptr, 0);
    D_ptr->f[13] += 1.35f * (1.0f - fmaxf(r_erb, 0.0f))
                  + 0.75f * (1.0f - fmaxf(r_fine, 0.0f));
}

__device__ __noinline__ void drum_loss_part1_tid0(
    const DrumRefFeaturesGpu* __restrict__ rf,
    const DrumMasksGpu* __restrict__ dm,
    DrumSmem* D_ptr
) {
    const DrumSmem& D = *D_ptr;
    float total = 0.0f;

    {
        float s_trans = 0.0f, s_body = 0.0f, s_tail = 0.0f, s_fine = 0.0f;
        #pragma unroll 1
        for (int b = 0; b < 24; ++b) {
            s_trans += fabsf(__ldg(&rf->erb_trans[b]) - D.erb_trans[b]);
            s_body  += fabsf(__ldg(&rf->erb_body[b])  - D.erb_body[b]);
            s_tail  += fabsf(__ldg(&rf->erb_tail[b])  - D.erb_tail[b]);
        }
        #pragma unroll 1
        for (int b = 0; b < 48; ++b) s_fine += fabsf(__ldg(&rf->fine_spec_db[b]) - D.fine_spec_db[b]);
        total += 1.25f * (s_trans / (24.0f * 16.0f))
               + 1.35f * (s_body  / (24.0f * 16.0f))
               + 0.55f * (s_tail  / (24.0f * 16.0f))
               + 0.55f * (s_fine  / (48.0f * 16.0f));
    }

    {
        float s_ep = 0.0f, s_et = 0.0f, s_ef = 0.0f;
        #pragma unroll 1
        for (int i = 0; i < 5; ++i)  s_ep += fabsf(__ldg(&rf->env_curve[i]) - D.env_curve[i]);
        #pragma unroll 1
        for (int i = 5; i < 20; ++i) s_et += fabsf(__ldg(&rf->env_curve[i]) - D.env_curve[i]);
        if (rf->has_far_tail != 0 && dm->has_far_tail != 0) {
            #pragma unroll 1
            for (int i = 0; i < 6; ++i) s_ef += fabsf(__ldg(&rf->far_tail_curve[i]) - D.far_tail_curve[i]);
            s_ef *= (1.0f / 6.0f);
        }
        total += 2.60f * (s_ep * 0.20f)
               + 1.00f * (s_et / 15.0f)
               + 2.20f * s_ef
               + 0.45f * fabsf(rf->decay_ratio - D.f[6]);
    }

    {
        total += 0.70f * (fabsf(log2f(fmaxf(D.f[0], 40.0f) / fmaxf(rf->centroid_trans, 40.0f))) / 2.5f);
        total += 1.40f * (fabsf(log2f(fmaxf(D.f[1], 40.0f) / fmaxf(rf->centroid_body,  40.0f))) / 2.5f);
        total += 1.60f * fabsf(rf->flatness_trans - D.f[2]);
        total += 1.40f * fabsf(rf->flatness_body  - D.f[3]);
        total += 1.10f * fabsf(rf->crest_trans - D.f[4]);
        total += 1.00f * fabsf(rf->crest_body  - D.f[5]);
        total += 1.80f * ((fabsf(rf->band_ratios[0] - D.band_ratios[0])
            + fabsf(rf->band_ratios[1] - D.band_ratios[1])
            + fabsf(rf->band_ratios[2] - D.band_ratios[2])) / 3.0f);
    }

    {
        const float am_r = rf->am_chatter;
        const float am_c = D.f[8];
        total += 2.50f * fmaxf(am_c - am_r - 0.03f, 0.0f);
        if (am_r > 0.12f) total += 1.80f * fmaxf(am_r * 0.70f - am_c, 0.0f);
        total += 2.50f * fmaxf(D.f[9] - rf->hf_band_chatter - 0.05f, 0.0f);
    }

    D_ptr->f[13] = total;
}

__device__ __noinline__ void drum_loss_part2_tid0(
    const DrumRefFeaturesGpu* __restrict__ rf,
    DrumSmem* D_ptr
) {
    const DrumSmem& D = *D_ptr;
    float total = D_ptr->f[13];

    {
        const float tonal_f0_w = fminf(fmaxf((0.22f - rf->flatness_body) / 0.07f, 0.0f), 1.0f);
        float cl_sum = 0.0f, f0_sum = 0.0f;
        int cl_cnt = 0, f0_cnt = 0;
        #pragma unroll 1
        for (int k = 0; k < 8; ++k) {
            const float rc = __ldg(&rf->centroid_curve[k]);
            if (rc > 0.0f) {
                const float cc = D.centroid_curve[k];
                cl_sum += (cc > 0.0f) ? (fabsf(cc - rc) / 2.5f) : 1.0f;
                cl_cnt++;
            }
            const float rfk = __ldg(&rf->f0_curve[k]);
            if (rfk > 0.0f) {
                const float cfk = D.f0_curve[k];
                f0_sum += (cfk > 0.0f) ? (fabsf(cfk - rfk) / 2.0f) : 1.0f;
                f0_cnt++;
            }
        }
        if (cl_cnt > 0) total += 0.65f * (cl_sum / (float)cl_cnt);
        if (f0_cnt > 0) total += tonal_f0_w * (0.90f * (f0_sum / (float)f0_cnt));

        float cs_sum = 0.0f, fs_sum = 0.0f;
        int cs_cnt = 0, fs_cnt = 0;
        #pragma unroll 1
        for (int k = 0; k < 7; ++k) {
            const float rc0 = __ldg(&rf->centroid_curve[k]), rc1 = __ldg(&rf->centroid_curve[k + 1]);
            if (rc0 > 0.0f && rc1 > 0.0f) {
                const float cc0 = D.centroid_curve[k], cc1 = D.centroid_curve[k + 1];
                const float cd = (cc0 > 0.0f && cc1 > 0.0f) ? (cc1 - cc0) : 0.0f;
                cs_sum += fabsf(cd - (rc1 - rc0)) / 1.5f;
                cs_cnt++;
            }
            const float rf0 = __ldg(&rf->f0_curve[k]), rf1 = __ldg(&rf->f0_curve[k + 1]);
            if (rf0 > 0.0f && rf1 > 0.0f) {
                const float cf0 = D.f0_curve[k], cf1 = D.f0_curve[k + 1];
                const float cd = (cf0 > 0.0f && cf1 > 0.0f) ? (cf1 - cf0) : 0.0f;
                fs_sum += fabsf(cd - (rf1 - rf0));
                fs_cnt++;
            }
        }
        if (cs_cnt > 0) total += 0.85f * (cs_sum / (float)cs_cnt);
        if (fs_cnt > 0) total += tonal_f0_w * (1.25f * (fs_sum / (float)fs_cnt));
    }

    {
        float ref_bp = 0.0f, ref_tp = 0.0f;
        #pragma unroll 1
        for (int b = 0; b < 24; ++b) {
            const float vb = __ldg(&rf->erb_body[b]); if (vb > ref_bp) ref_bp = vb;
            const float vt = __ldg(&rf->erb_trans[b]); if (vt > ref_tp) ref_tp = vt;
        }
        float max_inv_b = 0.0f, max_miss_b = 0.0f, max_dev_b = 0.0f;
        #pragma unroll 1
        for (int b = 0; b < 24; ++b) {
            const float rl = __ldg(&rf->erb_body[b]), cl = D.erb_body[b];
            if (cl > rl) {
                const float qw = fminf(fmaxf((ref_bp - rl) / 6.0f, 0.0f), 1.0f);
                const float ex = ((cl - rl) / 16.0f) * qw;
                if (ex > max_inv_b) max_inv_b = ex;
            } else if (rl > cl && ref_bp > 1e-3f) {
                const float pw = fminf(fmaxf(1.0f - (ref_bp - rl) / 14.0f, 0.0f), 1.0f);
                const float ms = ((rl - cl) / 16.0f) * pw;
                if (ms > max_miss_b) max_miss_b = ms;
            }
            const float bd = fabsf(rl - cl) / 16.0f;
            if (bd > max_dev_b) max_dev_b = bd;
            const float rlt = __ldg(&rf->erb_trans[b]), clt = D.erb_trans[b];
            if (rlt > clt && ref_tp > 1e-3f) {
                const float pwt = fminf(fmaxf(1.0f - (ref_tp - rlt) / 14.0f, 0.0f), 1.0f);
                const float mt = ((rlt - clt) / 16.0f) * pwt;
                if (mt > max_miss_b) max_miss_b = mt;
            }
            const float td = fabsf(rlt - clt) / 16.0f;
            if (td > max_dev_b) max_dev_b = td;
        }
        total += 1.80f * max_inv_b + 1.40f * max_miss_b + 0.45f * max_dev_b * max_dev_b;
    }

    {
        const float broadband_w = fminf(fmaxf((rf->flatness_body - 0.10f) / 0.15f, 0.0f), 1.0f);
        const float flat_def = fmaxf(rf->flatness_body - D.f[3] - 0.04f, 0.0f);
        const float crest_ex = fmaxf(D.f[5] - rf->crest_body - 0.08f, 0.0f);
        const float sf_w = fminf(fmaxf((rf->short_flat_p20 - 0.10f) / 0.10f, 0.0f), 1.0f);
        const float sf_def = fmaxf(rf->short_flat_p20 - D.f[11] - 0.04f, 0.0f);
        total += broadband_w * (2.20f * flat_def * flat_def + 2.50f * crest_ex * crest_ex
                              + sf_w * (18.0f * sf_def * sf_def + 4.0f * sf_def));
        const float fmr_ex = fmaxf(D.f[12] - rf->fine_mod_ring - 0.04f, 0.0f);
        total += 1.40f * fmr_ex * fmr_ex + 0.35f * fmr_ex;
        total += 2.50f * fmaxf(D.f[10] - rf->hf5_chatter - 0.06f, 0.0f);
    }

    D_ptr->f[13] = total;
}

extern "C" __global__ __launch_bounds__(256, 2) void resid_fp_eval_drum_loss_batch(
    const float* __restrict__ samples_in,      // [batch_size * sample_note_stride]
    const DrumRefFeaturesGpu* __restrict__ ref_feats,
    const DrumMasksGpu* __restrict__ masks_arr,
    const DrumLossJobGpu* __restrict__ jobs,
    float* __restrict__ out_losses,
    int32_t n_jobs,
    int32_t sample_note_stride
) {
    const int j = (int)blockIdx.x;
    if (j >= n_jobs) return;
    const int tid = (int)threadIdx.x;
    const int bdim = (int)blockDim.x;

    const DrumLossJobGpu job = jobs[j];
    const DrumRefFeaturesGpu* __restrict__ rf = &ref_feats[job.ref_idx];
    const DrumMasksGpu* __restrict__ dm = &masks_arr[job.ref_idx];
    const int n_samples = dm->n_samples;
    const float* __restrict__ wav = samples_in + (size_t)job.wav_idx * (size_t)sample_note_stride;

    __shared__ DrumSmem D;

    // 0. Peak amplitude check
    float l_pk = 0.0f;
    for (int i = tid; i < n_samples; i += bdim) {
        const float av = fabsf(__ldg(&wav[i]));
        if (av > l_pk) l_pk = av;
    }
    const float peak = block_reduce_max(l_pk, D.s_red, tid, bdim);
    if (peak < 1e-4f || n_samples < 64) {
        if (tid == 0) out_losses[j] = (rf->peak < 1e-4f) ? 0.0f : 100.0f;
        return;
    }
    const float inv_peak = 1.0f / peak;

    // 1. trans, body, tail window spec stats (cfg[0..2])
    drum_eval_window_stats(wav, n_samples, inv_peak, &dm->cfg[0], D.s_fft, D.s_red, D.erb_trans, &D.f[0], &D.f[2], &D.f[4], tid, bdim);
    drum_eval_window_stats(wav, n_samples, inv_peak, &dm->cfg[1], D.s_fft, D.s_red, D.erb_body,  &D.f[1], &D.f[3], &D.f[5], tid, bdim);
    {
        float dc_t, df_t, dcr_t;
        drum_eval_window_stats(wav, n_samples, inv_peak, &dm->cfg[2], D.s_fft, D.s_red, D.erb_tail, &dc_t, &df_t, &dcr_t, tid, bdim);
    }

    // 2. 3-band ratios (0..165 ms, cfg[3])
    {
        const DrumFftConfigGpu* __restrict__ c3 = &dm->cfg[3];
        drum_hann_fft_pow(wav, n_samples, c3->i0, c3->copy_len, c3->fft_len, inv_peak, D.s_fft, tid, bdim);
        const float* s_pow = (const float*)D.s_fft;
        float ll = 0.0f, lm = 0.0f, lh = 0.0f;
        for (int b = c3->b_lo_0  + tid; b < c3->b_lo_1;  b += bdim) ll += s_pow[b];
        for (int b = c3->b_mid_0 + tid; b < c3->b_mid_1; b += bdim) lm += s_pow[b];
        for (int b = c3->b_hi_0  + tid; b < c3->b_hi_1;  b += bdim) lh += s_pow[b];
        float e_lo, e_mid, e_hi, d0, d1, d2;
        block_reduce_sum6(ll, lm, lh, 0.0f, 0.0f, 0.0f, D.s_red, tid, bdim, &e_lo, &e_mid, &e_hi, &d0, &d1, &d2);
        if (tid == 0) {
            const float e_tot = fmaxf(e_lo + e_mid + e_hi, 1e-12f);
            D.band_ratios[0] = e_lo / e_tot;
            D.band_ratios[1] = e_mid / e_tot;
            D.band_ratios[2] = e_hi / e_tot;
        }
        __syncthreads();
    }

    // 3. 20-frame env_curve + optional 6-frame far_tail_curve (1 warp per frame)
    {
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        const int hop20 = dm->hop20;
        float l_emax = 0.0f;
        for (int fi = warp; fi < 20; fi += n_warps) {
            const int s0 = fi * hop20;
            const int s1 = ((s0 + hop20) < n_samples) ? (s0 + hop20) : n_samples;
            float r = 0.0f;
            if (s1 > s0) {
                float sq = 0.0f;
                for (int i = s0 + lane; i < s1; i += 32) {
                    const float v = __ldg(&wav[i]) * inv_peak;
                    sq += v * v;
                }
                const float sum_sq = warp_reduce_sum(sq);
                if (lane == 0) r = sqrtf(sum_sq / (float)(s1 - s0) + 1e-10f);
            }
            if (lane == 0) {
                D.env_curve[fi] = r;
                if (r > l_emax) l_emax = r;
            }
        }
        const float env_max = block_reduce_max(l_emax, D.s_red, tid, bdim);
        if (dm->has_far_tail != 0) {
            for (int fi = warp; fi < 6; fi += n_warps) {
                const int s0 = dm->start_far + fi * dm->hop_far;
                const int s1 = ((s0 + dm->hop_far) < n_samples) ? (s0 + dm->hop_far) : n_samples;
                float r = 0.0f;
                if (s1 > s0) {
                    float sq = 0.0f;
                    for (int i = s0 + lane; i < s1; i += 32) {
                        const float v = __ldg(&wav[i]) * inv_peak;
                        sq += v * v;
                    }
                    const float sum_sq = warp_reduce_sum(sq);
                    if (lane == 0) r = sqrtf(sum_sq / (float)(s1 - s0) + 1e-10f);
                }
                if (lane == 0) {
                    D.far_tail_curve[fi] = (env_max > 1e-6f) ? (r / env_max) : r;
                }
            }
        }
        __syncthreads();
        if (tid < 20 && env_max > 1e-6f) D.env_curve[tid] /= env_max;
        __syncthreads();
        if (tid == 0) {
            const float early_r = (D.env_curve[0] + D.env_curve[1] + D.env_curve[2]) / 3.0f;
            float late_r = 0.0f;
            for (int i = 6; i < 14; ++i) late_r += D.env_curve[i];
            late_r *= (1.0f / 8.0f);
            D.f[6] = late_r / fmaxf(early_r, 1e-6f); // decay_ratio
        }
        __syncthreads();
    }

    // 4. Chatter metrics (cfg[4], fft_len <= 1024 -> uses only s_fft[0..512], upper s_fft stores chat tables)
    {
        float* chat_base = (float*)&D.s_fft[1024]; // 24,584 B free!
        float* chat_rms   = chat_base;                     // [128]
        float* chat_act   = chat_base + 128;               // [128] (>0.5 => active)
        float* chat_fracs = chat_base + 256;               // [128 * 8 = 1024]
        float* chat_hfs   = chat_base + 1280;              // [128]
        float* chat_flat  = chat_base + 1408;              // [128]
        const int n_cf = dm->chat_n_frames;
        const int hop10 = dm->hop10;

        float am_chatter = 0.0f, hf_chatter = 0.0f;
        if (n_cf >= 5) {
            const int warp = tid >> 5;
            const int lane = tid & 31;
            const int n_warps = bdim >> 5;
            float l_maxr = 0.0f;
            for (int fi = warp; fi < n_cf; fi += n_warps) {
                const int s0 = fi * hop10;
                float sq = 0.0f;
                for (int i = lane; i < hop10; i += 32) {
                    const float v = __ldg(&wav[s0 + i]) * inv_peak;
                    sq += v * v;
                }
                const float sum_sq = warp_reduce_sum(sq);
                if (lane == 0) {
                    const float r = sqrtf(sum_sq / (float)hop10 + 1e-12f);
                    chat_rms[fi] = r;
                    chat_act[fi] = 0.0f;
                    if (r > l_maxr) l_maxr = r;
                }
            }
            const float max_rms = block_reduce_max(l_maxr, D.s_red, tid, bdim);
            if (max_rms > 1e-6f) {
                const float act_thresh = 0.08f * max_rms;
                const DrumFftConfigGpu* __restrict__ c4 = &dm->cfg[4];
                if (tid == 0) D.f[7] = 0.0f; // max_hf_sqrt
                __syncthreads();
                for (int fi = 3; fi < n_cf; ++fi) {
                    if (chat_rms[fi] <= act_thresh) continue;
                    drum_hann_fft_pow(wav, n_samples, fi * hop10, c4->copy_len, c4->fft_len, inv_peak, D.s_fft, tid, bdim);
                    const float* s_pow = (const float*)D.s_fft;
                    // Band fractions + HF sqrt + Flatness
                    float l_hf = 0.0f;
                    for (int b = c4->b_chat_hf_0 + tid; b < c4->b_chat_hf_1; b += bdim) l_hf += s_pow[b];
                    const float hf_e = block_reduce_sum(l_hf, D.s_red, tid, bdim);

                    const int cf0 = c4->b_chat_flat_0, cf1 = c4->b_chat_flat_1;
                    float l_fmax = 0.0f;
                    for (int b = cf0 + tid; b < cf1; b += bdim) {
                        if (s_pow[b] > l_fmax) l_fmax = s_pow[b];
                    }
                    const float flat_mp = block_reduce_max(l_fmax, D.s_red, tid, bdim);
                    const float fth = fmaxf(flat_mp * 1e-3f, 1e-12f);
                    float l_lg = 0.0f, l_ln = 0.0f, l_ac = 0.0f;
                    for (int b = cf0 + tid; b < cf1; b += bdim) {
                        const float pv = s_pow[b] + 1e-12f;
                        if (pv >= fth) { l_lg += logf(pv); l_ln += pv; l_ac += 1.0f; }
                    }
                    float s_lg, s_ln, dum_mx;
                    block_reduce_sum2_max1(l_lg, l_ln, 0.0f, D.s_red, tid, bdim, &s_lg, &s_ln, &dum_mx);
                    const float s_ac = block_reduce_sum(l_ac, D.s_red, tid, bdim);

                    if (tid == 0) {
                        chat_act[fi] = 1.0f;
                        float te = 0.0f;
                        for (int bi = 0; bi < 8; ++bi) {
                            const int b0 = c4->chat_b0[bi], b1 = c4->chat_b1[bi];
                            float sb = 0.0f;
                            for (int b = b0; b < b1; ++b) sb += s_pow[b];
                            chat_fracs[fi * 8 + bi] = sb;
                            te += sb;
                        }
                        const float inv_t = 1.0f / fmaxf(te, 1e-12f);
                        for (int bi = 0; bi < 8; ++bi) chat_fracs[fi * 8 + bi] *= inv_t;
                        const float hs = sqrtf(hf_e);
                        chat_hfs[fi] = hs;
                        if (hs > D.f[7]) D.f[7] = hs;
                        if ((int)s_ac >= 4) {
                            chat_flat[fi] = fminf(fmaxf(expf(s_lg / s_ac) / fmaxf(s_ln / s_ac, 1e-12f), 0.0f), 1.0f);
                        } else {
                            chat_flat[fi] = 0.0f;
                        }
                    }
                    __syncthreads();
                }
                if (tid == 0) {
                    const float max_hfs = D.f[7];
                    float am_sum = 0.0f, am_max = 0.0f, hf_sum = 0.0f, hf_max = 0.0f;
                    int am_cnt = 0, pair_cnt = 0;
                    for (int fi = 4; fi < n_cf; ++fi) {
                        const bool a1 = (chat_act[fi] > 0.5f), a0 = (chat_act[fi - 1] > 0.5f);
                        if (a1 || a0) {
                            const float aj = fabsf(chat_rms[fi] - chat_rms[fi - 1]) / max_rms;
                            am_sum += aj; if (aj > am_max) am_max = aj; am_cnt++;
                        }
                        if (!(a1 && a0)) continue;
                        float flux = 0.0f;
                        for (int bi = 0; bi < 8; ++bi) flux += fabsf(chat_fracs[fi * 8 + bi] - chat_fracs[(fi - 1) * 8 + bi]);
                        flux *= 0.5f;
                        const float hfj = (max_hfs > 1e-6f) ? (fabsf(chat_hfs[fi] - chat_hfs[fi - 1]) / max_hfs) : 0.0f;
                        const float flj = fabsf(chat_flat[fi] - chat_flat[fi - 1]);
                        const float hs = 0.50f * flux + 0.35f * hfj + 0.35f * flj;
                        hf_sum += hs; if (hs > hf_max) hf_max = hs; pair_cnt++;
                    }
                    am_chatter = (am_cnt > 0) ? (am_sum / (float)am_cnt + am_max) : 0.0f;
                    hf_chatter = (pair_cnt > 0) ? (hf_sum / (float)pair_cnt + hf_max) : 0.0f;
                }
            }
        }
        if (tid == 0) { D.f[8] = am_chatter; D.f[9] = hf_chatter; }
        __syncthreads();
    }

    // 5. 8-frame f0 & centroid trajectories (cfg[5], fft_len <= 2048)
    {
        if (tid < 8) { D.f0_curve[tid] = 0.0f; D.centroid_curve[tid] = 0.0f; }
        const int max_n = dm->traj_max_n;
        const int t_fft = dm->traj_fft_len;
        const int half_t = t_fft >> 1;
        if (max_n >= 128) {
            const DrumFftConfigGpu* __restrict__ c5 = &dm->cfg[5];
            if (tid < 8) {
                const int center = (int)llrintf(((float)tid + 0.5f) * (float)max_n * 0.125f);
                const int s0 = (center > half_t) ? (((center - half_t) < max_n - 1) ? (center - half_t) : (max_n - 1)) : 0;
                const int s1 = ((s0 + t_fft) < max_n) ? (s0 + t_fft) : max_n;
                D.traj_s0[tid] = s0;
                D.traj_s1[tid] = s1;
            }
            __syncthreads();
            const int warp = tid >> 5;
            const int lane = tid & 31;
            if (warp < 8) {
                const int s0 = D.traj_s0[warp];
                const int s1 = D.traj_s1[warp];
                float sq = 0.0f;
                for (int i = s0 + lane; i < s1; i += 32) {
                    const float v = __ldg(&wav[i]) * inv_peak;
                    sq += v * v;
                }
                const float sum_sq = warp_reduce_sum(sq);
                if (lane == 0) {
                    D.traj_rms[warp] = (s1 > s0) ? sqrtf(sum_sq / (float)(s1 - s0) + 1e-12f) : 0.0f;
                }
            }
            __syncthreads();
            if (tid == 0) {
                float mxr = 0.0f;
                for (int k = 0; k < 8; ++k) { if (D.traj_rms[k] > mxr) mxr = D.traj_rms[k]; }
                D.f[11] = mxr;
            }
            __syncthreads();
            const float mxr = D.f[11];
            if (mxr > 1e-6f) {
                const float act_th = fmaxf(0.05f * mxr, 0.015f);
                const float max_f = (float)dm->sr * 0.46f;
                for (int k = 0; k < 8; ++k) {
                    const float r = D.traj_rms[k];
                    const int s0 = D.traj_s0[k], s1 = D.traj_s1[k];
                    if (r <= act_th || s1 - s0 < 16) continue;
                    drum_hann_fft_pow(wav, n_samples, s0, s1 - s0, t_fft, inv_peak, D.s_fft, tid, bdim);
                    const float* s_pow = (const float*)D.s_fft;
                    const int b0 = c5->b_30_0, b1 = c5->b_30_1;
                    const int vb = (b1 > b0) ? (b1 - b0) : 0;
                    float lt = 0.0f, lbp = 0.0f, lpm = 0.0f;
                    int lbpk = 0;
                    for (int b = b0 + tid; b < b1; b += bdim) {
                        const float p = s_pow[b], pv = p + 1e-12f;
                        lt += pv; lbp += (float)b * pv;
                        if (p > lpm) { lpm = p; lbpk = b; }
                    }
                    // Warp/block reduce tot_p, sum_bp, max_p with b_peak
                    float tot_p, sum_bp, p_max;
                    block_reduce_sum2_max1(lt, lbp, lpm, D.s_red, tid, bdim, &tot_p, &sum_bp, &p_max);
                    // Find b_peak cleanly
                    if (tid == 0) D.s_red[90] = -1.0f;
                    __syncthreads();
                    if (lpm == p_max && p_max > 0.0f) D.s_red[90] = (float)lbpk;
                    __syncthreads();
                    const int b_peak = (int)D.s_red[90];

                    const float th = fmaxf(p_max * 1e-3f, 1e-12f);
                    float ll = 0.0f, ln = 0.0f, la = 0.0f;
                    for (int b = b0 + tid; b < b1; b += bdim) {
                        const float pv = s_pow[b] + 1e-12f;
                        if (pv >= th) { ll += logf(pv); ln += pv; la += 1.0f; }
                    }
                    float s_lg, s_ln, dum_mx;
                    block_reduce_sum2_max1(ll, ln, 0.0f, D.s_red, tid, bdim, &s_lg, &s_ln, &dum_mx);
                    const float s_ac = block_reduce_sum(la, D.s_red, tid, bdim);

                    if (tid == 0) {
                        const float chz = (sum_bp * c5->df) / fmaxf(tot_p, 1e-12f);
                        D.centroid_curve[k] = log2f(fmaxf(chz, 30.0f));
                        float flat = 1.0f;
                        if ((int)s_ac >= 4) {
                            flat = fminf(fmaxf(expf(s_lg / s_ac) / fmaxf(s_ln / s_ac, 1e-12f), 0.0f), 1.0f);
                        }
                        const float mean_p = tot_p / (float)(vb > 0 ? vb : 1);
                        const float crest_r = p_max / fmaxf(mean_p, 1e-12f);
                        if (flat < 0.30f && crest_r > 15.0f && b_peak >= 1 && p_max > 1e-9f) {
                            float bi_f = (float)b_peak;
                            if (b_peak + 1 < c5->n_bins) {
                                const float y0 = logf(s_pow[b_peak - 1] + 1e-12f);
                                const float y1 = logf(s_pow[b_peak] + 1e-12f);
                                const float y2 = logf(s_pow[b_peak + 1] + 1e-12f);
                                const float dp = y0 - 2.0f * y1 + y2;
                                if (fabsf(dp) > 1e-9f) {
                                    float delta = 0.5f * (y0 - y2) / dp;
                                    delta = fminf(fmaxf(delta, -0.5f), 0.5f);
                                    bi_f += delta;
                                }
                            }
                            float fp = fminf(fmaxf(bi_f * c5->df, 30.0f), max_f);
                            D.f0_curve[k] = log2f(fp);
                        }
                    }
                    __syncthreads();
                }
            }
        }
    }

    // 6. Fine 48-bin spectrum (cfg[6], fine_fft = 4096)
    {
        if (tid < 48) D.fine_pow_sum[tid] = 0.0f;
        __syncthreads();
        const DrumFftConfigGpu* __restrict__ c6 = &dm->cfg[6];
        const int fine_max_n = dm->fine_max_n;
        const int fine_step = dm->fine_step;
        int s0_f = 0, f_cnt = 0;
        while (s0_f < fine_max_n && f_cnt < 4) {
            const int s1_f = ((s0_f + 4096) < fine_max_n) ? (s0_f + 4096) : fine_max_n;
            if (s1_f > s0_f + 32) {
                drum_hann_fft_pow(wav, fine_max_n, s0_f, s1_f - s0_f, 4096, inv_peak, D.s_fft, tid, bdim);
                const float* s_pow = (const float*)D.s_fft;
                if (tid < 48) {
                    const uint8_t mode = c6->log48_mode[tid];
                    float bv = 0.0f;
                    if (mode == 1u) {
                        const int b0 = c6->log48_a[tid], b1 = c6->log48_b[tid];
                        float sp = 0.0f;
                        for (int b = b0; b <= b1; ++b) sp += s_pow[b];
                        bv = sp * c6->log48_f[tid];
                    } else if (mode == 2u) {
                        const int li = c6->log48_a[tid], hi = c6->log48_b[tid];
                        const float fr = c6->log48_f[tid];
                        bv = s_pow[li] * (1.0f - fr) + s_pow[hi] * fr;
                    }
                    D.fine_pow_sum[tid] += bv;
                }
                f_cnt++;
            }
            s0_f += fine_step;
            __syncthreads();
        }
        if (tid < 48) {
            const float inv_fc = 1.0f / (float)((f_cnt > 0) ? f_cnt : 1);
            D.fine_spec_db[tid] = 10.0f * log10f(D.fine_pow_sum[tid] * inv_fc + 1e-10f);
        }
        __syncthreads();
        if (tid == 0) {
            float fmx = -1e30f;
            for (int bi = 0; bi < 48; ++bi) { if (D.fine_spec_db[bi] > fmx) fmx = D.fine_spec_db[bi]; }
            D.f[10] = fmx;
        }
        __syncthreads();
        if (tid < 48) {
            D.fine_spec_db[tid] = fminf(fmaxf(D.fine_spec_db[tid] - D.f[10], -48.0f), 0.0f);
        }
        __syncthreads();
    }

    // 6b. Fine 2 ms modulation ring periodicity (fine_mod_ring -> D.f[12]), reusing &D.s_fft[1024]
    {
        const float fine_mod_ring = drum_eval_fine_mod_ring(
            wav, n_samples, dm->sr, inv_peak, &D.s_fft[1024], D.s_red, tid, bdim);
        if (tid == 0) D.f[12] = fine_mod_ring;
        __syncthreads();
    }

    // 6c. 5 ms sub-frame HF (>=400 Hz) chatter & short-frame flatness p20 (D.f[10], D.f[11])
    {
        drum_eval_hf5_chatter(
            wav, n_samples, dm, inv_peak, D.s_fft, D.s_red, &D.f[10], &D.f[11], tid, bdim);
        __syncthreads();
    }

    // 7. Compute scalar compute_drum_patch_loss on thread 0
    if (tid != 0) return;
    drum_loss_part1_tid0(rf, dm, &D);
    drum_loss_part2_tid0(rf, &D);
    drum_loss_corr_tid0(rf, &D);
    const float peak_floor = fminf(rf->peak, 0.25f);
    const float peak_def = fmaxf(logf(peak_floor / fmaxf(peak, 1e-4f)), 0.0f);
    out_losses[j] = D.f[13] + 0.5f * peak_def * peak_def + __ldg(&jobs[j].tonal_noise_pen);
}
