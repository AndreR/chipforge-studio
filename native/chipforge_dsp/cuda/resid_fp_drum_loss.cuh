#pragma once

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
        float ex_pen = 0.0f;
        if (rf->has_far_tail != 0 && dm->has_far_tail != 0) {
            float ex_sum = 0.0f, ex_max = 0.0f, max_rf = 0.0f;
            #pragma unroll 1
            for (int i = 0; i < 6; ++i) {
                const float r = __ldg(&rf->far_tail_curve[i]);
                const float c = D.far_tail_curve[i];
                s_ef += fabsf(r - c);
                if (r > max_rf) max_rf = r;
                const float ex = fmaxf(c - r - 0.03f, 0.0f);
                ex_sum += ex;
                if (ex > ex_max) ex_max = ex;
            }
            s_ef *= (1.0f / 6.0f);
            const float ex_mean = ex_sum * (1.0f / 6.0f);
            const float quiet_w = fminf(fmaxf((0.08f - max_rf) * (1.0f / 0.06f), 0.0f), 1.0f);
            ex_pen = (1.50f * ex_mean + 3.00f * ex_max * ex_max)
                   + quiet_w * (6.00f * ex_mean + 14.00f * ex_max * ex_max);
        } else {
            float ex_sum = 0.0f, ex_max = 0.0f, max_rf = 0.0f;
            #pragma unroll 1
            for (int i = 14; i < 20; ++i) {
                const float r = __ldg(&rf->env_curve[i]);
                const float c = D.env_curve[i];
                if (r > max_rf) max_rf = r;
                const float ex = fmaxf(c - r - 0.03f, 0.0f);
                ex_sum += ex;
                if (ex > ex_max) ex_max = ex;
            }
            const float ex_mean = ex_sum * (1.0f / 6.0f);
            const float quiet_w = fminf(fmaxf((0.08f - max_rf) * (1.0f / 0.06f), 0.0f), 1.0f);
            ex_pen = (1.50f * ex_mean + 3.00f * ex_max * ex_max)
                   + quiet_w * (6.00f * ex_mean + 14.00f * ex_max * ex_max);
        }
        total += 2.60f * (s_ep * 0.20f)
               + 1.00f * (s_et / 15.0f)
               + 2.20f * s_ef
               + ex_pen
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
