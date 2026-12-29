#pragma once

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
    float   s_tmp_diffs[24];
    float   s_early_acf_wk;
    float   s_sust_acf_wk;
    float   s_max_dc_off;
    int32_t s_early_pow_cnt;

    // Schedule boundaries & active frame counters
    int32_t gate_f;
    int32_t rise_frame;
    int32_t att_end;
    int32_t early_end;
    int32_t sust_start;
    int32_t sust_mid;
    int32_t rel_mid;
    int32_t rel_end;
    int32_t a_len;
    int32_t last_aud_f;
    int32_t sust_active_cnt;
    int32_t early_flat_cnt;
    int32_t sust_flat_cnt;
    int32_t rough_cnt;
    int32_t early_bf_cnt;
    int32_t sust_bf_cnt;
    int32_t b_act_end;
    int32_t b_min_hi;
    int32_t inter_peak_aud_cnt;
    int32_t inter_peak_sust_cnt;

    // Frame-accumulated perceptual metrics & discontinuity maxima
    float   early_flat_sum;
    float   early_crest_sum;
    float   sust_flat_sum;
    float   sust_crest_sum;
    float   att_seq_sum;
    float   rough_sum_d;
    float   rough_max_d;
    float   max_spec_jump;
    float   max_hf_erb_burst;
    float   early_pitch_top1;
    float   early_pitch_top2;
    float   max_full_erb_burst;
    float   max_up_erb_jump;
    float   max_dc_thump;
    float   max_erb_notch;
    float   am_mod_fast;
    float   early_bf_sum;
    float   sust_bf_sum;
    float   erb_2d_loss;
    float   inter_peak_aud_sum;
    float   inter_peak_sust_sum;
    float   am_mod_slow;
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

        S.gate_f = gate_f;
        S.rise_frame = rise_frame;
        S.att_end = att_end;
        S.early_end = early_end;
        S.sust_start = sust_start;
        S.sust_mid = sust_mid;
        S.rel_mid = rel_mid;
        S.rel_end = rel_end;
        S.a_len = a_len;
        S.last_aud_f = last_aud_f;
        S.sust_active_cnt = 0;
        S.early_flat_cnt = 0;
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

        S.sust_flat_cnt = 0;
        S.rough_cnt = 0;
        S.early_bf_cnt = 0;
        S.sust_bf_cnt = 0;
        S.b_act_end = b_act_end;
        S.b_min_hi = b_min_hi;
        S.inter_peak_aud_cnt = 0;
        S.inter_peak_sust_cnt = 0;
        S.early_flat_sum = 0.0f;
        S.early_crest_sum = 0.0f;
        S.sust_flat_sum = 0.0f;
        S.sust_crest_sum = 0.0f;
        S.att_seq_sum = 0.0f;
        S.rough_sum_d = 0.0f;
        S.rough_max_d = 0.0f;
        S.max_spec_jump = 0.0f;
        S.max_hf_erb_burst = 0.0f;
        S.early_pitch_top1 = 0.0f;
        S.early_pitch_top2 = 0.0f;
        S.max_full_erb_burst = 0.0f;
        S.max_up_erb_jump = 0.0f;
        S.max_dc_thump = 0.0f;
        S.max_erb_notch = 0.0f;
        S.am_mod_fast = 0.0f;
        S.early_bf_sum = 0.0f;
        S.sust_bf_sum = 0.0f;
        S.erb_2d_loss = 0.0f;
        S.inter_peak_aud_sum = 0.0f;
        S.inter_peak_sust_sum = 0.0f;
        S.am_mod_slow = 0.0f;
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
    const int gate_f = S.gate_f;
    const int att_end = S.att_end;
    const int early_end = S.early_end;
    const int sust_start = S.sust_start;
    const int sust_mid = S.sust_mid;
    const int rel_end = S.rel_end;
    const int a_len = S.a_len;
    const int sust_s0 = (gate_f > sust_start) ? sust_start : 0;
    const int sust_s1 = gate_f;
    const bool has_sub = (m->has_sub != 0);
    const bool has_inter = (m->has_inter != 0);
    const float f0_f32 = m->f0;
    const float f0_floor = f0_f32 * 0.8f;
    const float dc_max_hz = m->dc_max_hz;
    const int last_aud_f_r = S.last_aud_f;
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
        if (accum_sust) S.sust_active_cnt += 1;
        if (accum_early) S.s_early_pow_cnt += 1;
        if (has_inter) {
            const float pk_ratio = fmaxf(max_int_p / fmaxf(max_tot_p, 1e-12f), 1e-5f);
            const float pk_db = fminf(fmaxf(10.0f * log10f(pk_ratio), -45.0f), 0.0f);
            const float frame_ip = fminf(fmaxf((pk_db + 45.0f) * (1.0f / 45.0f), 0.0f), 1.0f);
            const int aud_end_ip = (last_aud_f_r < n_frames) ? last_aud_f_r : n_frames;
            if (f >= att_end && f < aud_end_ip && S.s_norm_rms[f] >= 0.04f) {
                S.inter_peak_aud_sum += frame_ip; S.inter_peak_aud_cnt += 1;
            }
            if (f >= sust_s0 && f < sust_s1) {
                S.inter_peak_sust_sum += frame_ip; S.inter_peak_sust_cnt += 1;
            }
        }

        if (f < a_len) {
            float sq = 0.0f;
            for (int b = 0; b < 24; ++b) {
                const float d = __ldg(&rf->att_erb_seq[f * 24 + b]) - S.s_erb_cur[b];
                sq += d * d * c_loss_erb_w[b];
            }
            S.att_seq_sum += sq;
        }

        // ERB Roughness (pairs f-1, f inside r_s0..r_s1)
        if (f > r_s0 && f < r_s1 && S.s_norm_rms[f - 1] >= 0.03f && S.s_norm_rms[f] >= 0.03f) {
            float s = 0.0f;
            for (int b = 0; b < 24; ++b) {
                const float d = S.s_erb_cur[b] - S.s_erb_prev1[b];
                s += d * d * m->erb_error_weights[b];
            }
            const float sd = sqrtf(s);
            S.rough_sum_d += sd;
            if (sd > S.rough_max_d) S.rough_max_d = sd;
            S.rough_cnt += 1;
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
                if (sj > S.max_spec_jump) S.max_spec_jump = sj;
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
            if (uj > S.max_up_erb_jump) S.max_up_erb_jump = uj;

            const float dc_j1 = fmaxf(S.s_dc_ratio[f] - S.s_dc_ratio[f - 1], 0.0f);
            if (dc_j1 > S.max_dc_thump) S.max_dc_thump = dc_j1;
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
            if (avg_hf > S.max_hf_erb_burst) S.max_hf_erb_burst = avg_hf;
            if (full_sp > S.max_full_erb_burst) S.max_full_erb_burst = full_sp;
            if (avg_notch > S.max_erb_notch) S.max_erb_notch = avg_notch;
            const float dc_s2 = fmaxf(S.s_dc_ratio[f - 1] - 0.5f * (S.s_dc_ratio[f - 2] + S.s_dc_ratio[f]), 0.0f);
            if (dc_s2 > S.max_dc_thump) S.max_dc_thump = dc_s2;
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
                if (in_early_flat) { S.early_flat_sum += flat_f; S.early_crest_sum += crest_f; S.early_flat_cnt += 1; }
                if (in_sust_flat)  { S.sust_flat_sum += flat_f; S.sust_crest_sum += crest_f; S.sust_flat_cnt += 1; }
            }
            __syncthreads();
        }
    }

    // 3b. Active-Span Spectral Flatness ([50 Hz .. max(1200 Hz, f_98%)] capped at 9500 Hz)
    {
        const int b_act_end = S.b_act_end;
        const int b_min_hi = S.b_min_hi;
        const int aud_end_bf = (last_aud_f_r < n_frames) ? last_aud_f_r : n_frames;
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
                        if (in_early_bf) { S.early_bf_sum += frame_bf; S.early_bf_cnt += 1; }
                        if (in_sust_bf)  { S.sust_bf_sum += frame_bf; S.sust_bf_cnt += 1; }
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
                if (d >= S.early_pitch_top1) { S.early_pitch_top2 = S.early_pitch_top1; S.early_pitch_top1 = d; }
                else if (d > S.early_pitch_top2) { S.early_pitch_top2 = d; }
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
    const int gate_f = S.gate_f;
    const int att_end = S.att_end;
    const int early_end = S.early_end;
    const int sust_start = S.sust_start;
    const int sust_mid = S.sust_mid;
    const int rel_mid = S.rel_mid;
    const int rel_end = S.rel_end;
    const int a_len = S.a_len;
    const int last_aud_f = S.last_aud_f;
    const int sust_s0 = (gate_f > sust_start) ? sust_start : 0;
    const int sust_s1 = gate_f;
    const int active_sust_cnt = S.sust_active_cnt;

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
        if (S.sust_active_cnt > 0) {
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
            S.am_mod_fast = fminf(sqrtf(sum_a2 * 2.0f) / am_norm, 1.0f);
            S.am_mod_slow = fminf(sqrtf(sum_s2 * 2.0f) / am_norm, 1.0f);
        }
    } else if (tid == 0) {
        S.am_mod_fast = 0.0f;
        S.am_mod_slow = 0.0f;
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
            S.erb_2d_loss = 0.28f * corr_d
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

    // Aggregate per-segment RMS scalars for dev_loss_envelope_core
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
    int ed_len = (gate_f < 16) ? gate_f : 16;
    ed_len = (ed_len > 1) ? (ed_len - 1) : 0;
    if (ed_len > 15) ed_len = 15;

    // Normalize STFT-accumulated Harmonics H1..H16 & 24-Band ERB in-place in SMEM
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
        S.s_harm_early[i] = eh;
        S.s_harm_sust_e[i] = she;
        S.s_harm_sust_l[i] = shl;
        S.s_harm_sust_sum[i] = flick;
        S.s_harm_rel[i] = rh;
    }
    for (int b = 0; b < 24; ++b) {
        const float ae = S.s_erb_att[b] * inv_att;
        const float see = S.s_erb_sust_e[b] * inv_se;
        const float sel = has_sl ? (S.s_erb_sust_l[b] * inv_sl) : see;
        const float re = has_rel ? (S.s_erb_rel[b] * inv_rel) : sel;
        S.s_erb_att[b] = ae;
        S.s_erb_sust_e[b] = see;
        S.s_erb_sust_l[b] = sel;
        S.s_erb_rel[b] = re;
    }

    // Aggregate STFT roughness, impurity, flatness/ACF, centroid & RMS dropout scalars
    const float spec_rough = (S.rough_cnt > 0) ? (S.rough_sum_d / (float)S.rough_cnt + 0.65f * S.rough_max_d) : 0.0f;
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
            interharm_pk = (S.inter_peak_aud_cnt > 0) ? (S.inter_peak_aud_sum / (float)S.inter_peak_aud_cnt)
                : ((S.inter_peak_sust_cnt > 0) ? (S.inter_peak_sust_sum / (float)S.inter_peak_sust_cnt) : 0.0f);
        }
    }

    const float ef = (S.early_flat_cnt > 0) ? (S.early_flat_sum / (float)S.early_flat_cnt) : 0.0f;
    const float ec = (S.early_flat_cnt > 0) ? (S.early_crest_sum / (float)S.early_flat_cnt) : 0.0f;
    const float sf = (S.sust_flat_cnt > 0) ? (S.sust_flat_sum / (float)S.sust_flat_cnt) : ef;
    const float sc = (S.sust_flat_cnt > 0) ? (S.sust_crest_sum / (float)S.sust_flat_cnt) : ec;
    const float ebf = (S.early_bf_cnt > 0) ? (S.early_bf_sum / (float)S.early_bf_cnt) : 0.0f;
    const float sbf = (S.sust_bf_cnt > 0) ? (S.sust_bf_sum / (float)S.sust_bf_cnt) : ebf;
    // Match CPU features.rs / resid_fp_extract_features_batch: empty early or sustain windows independently return 0.0f.
    const float wk_early_acf = (S.s_early_pow_cnt > 0) ? S.s_early_acf_wk : 0.0f;
    const float wk_sust_acf = (S.sust_active_cnt > 0) ? S.s_sust_acf_wk : 0.0f;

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

    float max_rms_dropout = 0.0f;
    {
        const int gate_end = (gate_f < n_frames) ? gate_f : n_frames;
        for (int i = 2; i < gate_end; ++i) {
            if (i + 1 < gate_end) {
                const float b1 = fminf(S.s_norm_rms[i - 1], S.s_norm_rms[i + 1]);
                if (b1 >= 0.12f && b1 > S.s_norm_rms[i]) {
                    const float dip = b1 - S.s_norm_rms[i];
                    const float df = fminf(fmaxf(dip / b1, 0.0f), 1.0f);
                    const float dropout_sc = dip * df * df;
                    if (dropout_sc > max_rms_dropout) max_rms_dropout = dropout_sc;
                }
            }
            if (i + 2 < gate_end) {
                const float b2 = fminf(S.s_norm_rms[i - 1], S.s_norm_rms[i + 2]);
                const float c2 = fmaxf(S.s_norm_rms[i], S.s_norm_rms[i + 1]);
                if (b2 >= 0.12f && b2 > c2) {
                    const float dip = b2 - c2;
                    const float df = fminf(fmaxf(dip / b2, 0.0f), 1.0f);
                    const float dropout_sc = dip * df * df;
                    if (dropout_sc > max_rms_dropout) max_rms_dropout = dropout_sc;
                }
            }
        }
    }

    // Shared melodic loss evaluation (1:1 formula parity with resid_fp_eval_loss_batch)
    const float att_seq_loss = (a_len > 0) ? (S.att_seq_sum / (float)a_len) : 0.0f;
    float sample_loss = dev_loss_headroom(
        rf, cand_env_peak, cand_raw_peak, cand_raw_rms,
        vel_dyn, genome_ad, genome_gatetimer, multispeed
    );
    sample_loss += dev_loss_envelope_core(
        rf, S.s_norm_rms, n_frames, gate_f,
        cand_se_r, cand_sl_r, cand_rl_r, cand_rll_r,
        &S.s_norm_rms[1], ed_len
    );
    sample_loss += 0.14f * att_seq_loss + static_pitch_loss
        + dev_loss_early_pitch(rf, S.early_pitch_top2, fast_f1_loss);
    sample_loss += dev_loss_harmonics_and_fine(
        rf, S.s_harm_early, S.s_harm_sust_e, S.s_harm_sust_l,
        S.s_harm_sust_sum, S.s_harm_rel, S.s_fine
    );
    sample_loss += dev_loss_erb_24(
        rf, S.s_erb_att, S.s_erb_sust_e, S.s_erb_sust_l, S.s_erb_rel, brightness
    );
    sample_loss += S.erb_2d_loss;
    sample_loss += dev_loss_roughness_and_am(
        rf, spec_rough, amp_rough, S.am_mod_fast, S.am_mod_slow
    );
    sample_loss += dev_loss_impurity_flatness_acf(
        rf, sub_rumble, interharm, interharm_pk,
        ef, sf, ebf, sbf, ec, sc, wk_early_acf, wk_sust_acf, fast_f1_loss
    );
    sample_loss += dev_loss_chroma_and_centroid(
        rf, S.s_chroma, att_c, sust_c, att_c - sust_c
    );
    sample_loss += dev_loss_spectral_smoothness_guards(
        rf, S.max_spec_jump, S.max_hf_erb_burst, S.max_full_erb_burst,
        S.max_up_erb_jump, S.max_dc_thump, S.s_max_dc_off, S.max_erb_notch, max_rms_dropout
    );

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
