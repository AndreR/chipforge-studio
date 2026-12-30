#pragma once

// ============================================================================
// Phase 2: GPU-Native Scalar Patch Loss Kernel & Shared Sub-Evaluators
// Mirrors loss.rs::compute_patch_loss_ms + optional eval_fine_am_ring_penalty.
// Shared __device__ helpers are reused 1:1 by resid_fp_stft_bank.cuh.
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

// Note: Candidate pointer arguments across these shared helpers use plain generic pointers
// (NOT __ldg) so callers can pass either global GpuAudioFeatures* fields or shared StftEvalSmem* slices.

__device__ __forceinline__ float dev_loss_headroom(
    const GpuAudioFeatures* __restrict__ rf,
    float cand_env_peak,
    float cand_raw_peak,
    float cand_raw_rms,
    float vel_dyn,
    uint8_t genome_ad,
    uint8_t genome_gatetimer,
    uint8_t multispeed
) {
    const int32_t r_gf = rf->gate_frames;
    const float tick_ms = 20.0f / (float)((multispeed >= 1u) ? multispeed : 1u);
    const float env_starv = fmaxf(logf(0.98f / fmaxf(cand_env_peak, 1e-3f)), 0.0f);
    const float cand_att_ms = c_loss_att_ms[(genome_ad >> 4) & 0x0Fu];
    const float raw_gate_ms = fmaxf((float)r_gf * 20.0f, 30.0f);
    const float gt_cut_ms = ((genome_gatetimer & 0x40u) != 0u)
        ? 0.0f
        : fminf((float)(genome_gatetimer & 0x3Fu) * tick_ms, 35.0f);
    const float eff_gate_ms = fmaxf(raw_gate_ms - gt_cut_ms, 25.0f);
    const float ref_att_frac = fminf(fmaxf(rf->onset_rise_ms / eff_gate_ms, 0.0f), 0.90f);
    const float max_att_frac = fmaxf(0.30f, ref_att_frac);
    const float att_lag_ex = fmaxf((cand_att_ms / eff_gate_ms) - max_att_frac, 0.0f);
    const float att_lag_w = 4.5f;
    // Unscaled by vel_dyn: mirrors patch_loss.rs (SID renders at full chip amplitude).
    const float peak_floor = fminf(rf->raw_peak, 0.32f);
    const float peak_deficit = fmaxf(logf(peak_floor / fmaxf(cand_raw_peak, 1e-4f)), 0.0f);
    const float peak_ceil = fmaxf(rf->raw_peak, 1.65f);
    const float peak_excess = fmaxf(cand_raw_peak - peak_ceil, 0.0f);
    const float sust_rms_scale = fminf(fmaxf(rf->sust_late_rms / 0.35f, 0.0f), 1.0f);
    const float target_rms = fmaxf(rf->raw_rms, 0.24f * sust_rms_scale) * fminf(fmaxf(vel_dyn, 0.20f), 1.0f);
    const float rms_deficit = fmaxf(logf(target_rms / fmaxf(cand_raw_rms, 1e-4f)), 0.0f);
    const float rms_def_w = 1.2f * fmaxf(sust_rms_scale, 0.20f);
    return 3.0f * env_starv * env_starv
        + att_lag_w * att_lag_ex * att_lag_ex
        + 1.8f * peak_deficit * peak_deficit
        + 3.0f * peak_excess * peak_excess
        + rms_def_w * rms_deficit * rms_deficit;
}

__device__ __forceinline__ float dev_loss_envelope_core(
    const GpuAudioFeatures* __restrict__ rf,
    const float* cand_rms,
    int32_t c_nf,
    int32_t c_gf,
    float cand_se_r,
    float cand_sl_r,
    float cand_rl_r,
    float cand_rll_r,
    const float* cand_ed_curve,
    int32_t cand_ed_len
) {
    const int32_t r_nf = rf->n_frames;
    const int32_t nf = (r_nf < c_nf) ? r_nf : c_nf;
    const int32_t r_gf = rf->gate_frames;
    float env_sum = 0.0f, db_l1_sum = 0.0f, db_l2_sum = 0.0f;
    float tail_cut_sum = 0.0f, tail_cut_w = 0.0f;
    const int32_t tail_start = ((r_gf / 4) > 2) ? (r_gf / 4) : 2;
    const int32_t rel_s = (r_gf < nf) ? r_gf : nf;

    float rel_rms_sum = 0.0f, rel_db_sum = 0.0f, rel_drop_def_sum = 0.0f, rel_slope_err_sum = 0.0f;
    int32_t rel_drop_cnt = 0;
    float prev_rlin = 0.0f, prev_clin = 0.0f, prev_rdb = 0.0f, prev_cdb = 0.0f;

    for (int32_t i = 0; i < nf; ++i) {
        const float rlin = __ldg(&rf->rms[i]);
        const float clin = cand_rms[i];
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
    const float sust_late_def = fmaxf(rf->sust_late_rms - cand_sl_r, 0.0f);
    const float tail_collapse_loss = 4.0f * tail_cut_loss
        + 12.0f * tail_cut_loss * tail_cut_loss
        + 3.2f * sust_late_def * sust_late_def;

    float rel_env_loss = 0.0f;
    if (nf > rel_s + 1) {
        const float rel_len = (float)(nf - rel_s);
        rel_env_loss = (rel_rms_sum / rel_len) + 1.2f * (rel_db_sum / rel_len)
            + 1.8f * ((rel_drop_cnt > 0) ? (rel_drop_def_sum / (float)rel_drop_cnt) : 0.0f)
            + 1.5f * (rel_slope_err_sum / (float)(nf - rel_s - 1));
    }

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
        const float v = cand_rms[t];
        if (cand_t50 == c_gf && v >= 0.50f) cand_t50 = t;
        if (v >= 0.90f) { cand_t90 = t; break; }
    }
    const float d_t50 = log2f(((float)cand_t50 + 3.0f) / ((float)ref_t50 + 3.0f)) / 1.5f;
    const float d_t90 = log2f(((float)cand_t90 + 3.0f) / ((float)ref_t90 + 3.0f)) / 1.5f;
    const float env_ramp_loss = 0.16f * d_t50 * d_t50 + 0.18f * d_t90 * d_t90;

    const float d_se_r = rf->sust_early_rms - cand_se_r;
    const float d_sl_r = rf->sust_late_rms - cand_sl_r;
    const float d_rl_r = rf->rel_rms - cand_rl_r;
    const float d_rll_r = rf->rel_late_rms - cand_rll_r;
    const float decay_drop_loss = 0.45f * (d_se_r * d_se_r + d_sl_r * d_sl_r)
        + 0.25f * (d_rl_r * d_rl_r)
        + 0.45f * (d_rll_r * d_rll_r);

    float rel_def_loss = 0.0f;
    if (rf->rel_rms > 0.08f) {
        const float d = fmaxf(rf->rel_rms - cand_rl_r - 0.04f, 0.0f) / 0.25f;
        rel_def_loss = 0.35f * d * d;
    }

    const int32_t n_ed = (rf->early_decay_len < cand_ed_len) ? rf->early_decay_len : cand_ed_len;
    float early_decay_loss = 0.0f;
    if (n_ed >= 2) {
        float l1_sum = 0.0f, slope_sum = 0.0f;
        float prev_r = 0.0f, prev_c = 0.0f;
        for (int32_t k = 0; k < n_ed; ++k) {
            const float rv = __ldg(&rf->early_decay_curve[k]);
            const float cv = cand_ed_curve[k];
            l1_sum += fabsf(rv - cv);
            if (k > 0) slope_sum += fabsf((rv - prev_r) - (cv - prev_c));
            prev_r = rv;
            prev_c = cv;
        }
        early_decay_loss = (l1_sum / (float)n_ed) + 1.5f * (slope_sum / (float)(n_ed - 1));
    }

    const float rel_hang_ex = fmaxf(cand_rll_r - rf->rel_late_rms - 0.05f, 0.0f);
    const float sust_hang_ex = fmaxf(cand_sl_r - rf->sust_late_rms - 0.08f, 0.0f);
    const float hang_loss = 0.65f * rel_hang_ex * rel_hang_ex + 0.45f * sust_hang_ex * sust_hang_ex;

    return 0.16f * env_loss
        + 0.24f * env_db_loss
        + tail_collapse_loss
        + 0.18f * early_decay_loss
        + 0.07f * decay_drop_loss
        + rel_def_loss
        + 0.22f * rel_env_loss
        + hang_loss
        + env_ramp_loss;
}

__device__ __forceinline__ float dev_loss_early_pitch(
    const GpuAudioFeatures* __restrict__ rf,
    float cand_early_pitch_dev_st,
    bool fast_f1_loss
) {
    if (!fast_f1_loss && rf->tonal_strength >= 0.35f && rf->p95_pitch_dev_cents < 40.0f) {
        const float ex = fmaxf(cand_early_pitch_dev_st - rf->early_pitch_dev_st - 0.65f, 0.0f);
        return 1.8f * ex + 2.5f * ex * ex;
    }
    return 0.0f;
}

__device__ __forceinline__ float dev_loss_harmonics_and_fine(
    const GpuAudioFeatures* __restrict__ rf,
    const float* cand_eh,
    const float* cand_she,
    const float* cand_shl,
    const float* cand_shf,
    const float* cand_rh,
    const float* cand_fine
) {
    float early_h_sum = 0.0f, sust_h_sum = 0.0f, rel_h_sum = 0.0f;
    float sust_h_invented_max = 0.0f, sust_h_deficit_max = 0.0f, low_h14_sum = 0.0f;
    float low_h_slope_sq_sum = 0.0f, prev_ref_h = 0.0f, prev_cand_h = 0.0f;
    for (int32_t i = 0; i < 16; ++i) {
        const float de = __ldg(&rf->early_harm[i]) - cand_eh[i];
        const float rse = __ldg(&rf->sust_harm_early[i]);
        const float rsl = __ldg(&rf->sust_harm_late[i]);
        const float cse = cand_she[i];
        const float csl = cand_shl[i];
        const float dse = rse - cse;
        const float dsl = rsl - csl;
        const float dsf = __ldg(&rf->sust_harm_flicker[i]) - cand_shf[i];
        const float dr = __ldg(&rf->rel_harm[i]) - cand_rh[i];

        early_h_sum += de * de;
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
        rel_h_sum += dr * dr;
        if (i < 4) low_h14_sum += 0.25f * de * de + 0.35f * dse * dse + 0.40f * dsl * dsl;
    }

    float sust_fine_excess_max = 0.0f;
    float sust_fine_excess_sq_sum = 0.0f;
    float sust_fine_deficit_sq_sum = 0.0f;
    float sust_fine_prom_max = 0.0f;
    float sust_fine_prom_sq_sum = 0.0f;
    for (int32_t b = 0; b < 48; ++b) {
        const float rf_s = __ldg(&rf->sust_fine_spec[b]);
        const float cf_s = cand_fine[b];
        const float ex_f = fmaxf((cf_s - rf_s) - 0.10f, 0.0f);
        if (ex_f > sust_fine_excess_max) sust_fine_excess_max = ex_f;
        sust_fine_excess_sq_sum += ex_f * ex_f;
        if (rf_s > 0.25f) {
            const float def_f = fmaxf(rf_s - cf_s - 0.12f, 0.0f);
            sust_fine_deficit_sq_sum += def_f * def_f;
        }
        if (b >= 1 && b < 47) {
            const float r_base = 0.5f * (__ldg(&rf->sust_fine_spec[b - 1]) + __ldg(&rf->sust_fine_spec[b + 1]));
            const float c_base = 0.5f * (cand_fine[b - 1] + cand_fine[b + 1]);
            const float r_prom = fmaxf(rf_s - r_base, 0.0f);
            const float c_prom = fmaxf(cf_s - c_base, 0.0f);
            const float aud_w = fminf(fmaxf((cf_s - 0.25f) * (1.0f / 0.35f), 0.0f), 1.0f);
            const float prom_ex = fmaxf(c_prom - r_prom - 0.06f, 0.0f) * aud_w;
            if (prom_ex > sust_fine_prom_max) sust_fine_prom_max = prom_ex;
            sust_fine_prom_sq_sum += prom_ex * prom_ex;
        }
    }

    return 0.05f * (early_h_sum * (1.0f / 16.0f))
        + 0.15f * (sust_h_sum * (1.0f / 16.0f))
        + 0.45f * sust_h_invented_max * sust_h_invented_max
        + 0.18f * sust_h_deficit_max * sust_h_deficit_max
        + 0.75f * sust_fine_excess_max * sust_fine_excess_max
        + 0.60f * (sust_fine_excess_sq_sum * (1.0f / 48.0f))
        + 0.25f * (sust_fine_deficit_sq_sum * (1.0f / 48.0f))
        + 1.50f * sust_fine_prom_max * sust_fine_prom_max
        + 1.20f * (sust_fine_prom_sq_sum * (1.0f / 46.0f))
        + 0.12f * (low_h14_sum * 0.25f)
        + 0.10f * (low_h_slope_sq_sum * (1.0f / 5.0f))
        + 0.03f * (rel_h_sum * (1.0f / 16.0f));
}

__device__ __forceinline__ float dev_loss_erb_24(
    const GpuAudioFeatures* __restrict__ rf,
    const float* cand_ae,
    const float* cand_see,
    const float* cand_sel,
    const float* cand_re,
    float brightness
) {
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

        const float sd_e = cand_see[b] - ref_se;
        const float sd_l = cand_sel[b] - ref_sl;
        const float sd = 0.45f * sd_e + 0.55f * sd_l;
        const float rd = cand_re[b] - ref_r;
        const float ad = cand_ae[b] - ref_a;

        sust_erb_early_loss += sd_e * sd_e * w_b;
        sust_erb_late_loss  += sd_l * sd_l * w_b;
        rel_erb_loss += rd * rd * w_b;
        att_erb_loss += ad * ad * w_b;

        const float w_abs = fabsf(sd) * sqrtf(c_loss_erb_pk_w[b]);
        if (w_abs > max_w_abs) max_w_abs = w_abs;
        const float inv_ex = fmaxf(sd - 0.04f, 0.0f);
        if (inv_ex > sust_invented_max) sust_invented_max = inv_ex;

        if (b >= LOSS_ERB_PRES_B0 && b < LOSS_ERB_PRES_B1) {
            pres_sum += 0.45f * sd_e * sd_e + 0.55f * sd_l * sd_l;
            att_pres_sum += ad * ad;
            const float miss_e = fmaxf(-sd_e, 0.0f);
            const float miss_l = fmaxf(-sd_l, 0.0f);
            const float s_miss = fmaxf(miss_l, miss_e * 0.85f);
            pres_miss_sum += 0.45f * miss_e * miss_e + 0.55f * miss_l * miss_l;
            if (s_miss > pres_miss_max) pres_miss_max = s_miss;
        }
        if (b >= LOSS_ERB_HF_B0) {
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
    const float presence_erb_loss = (pres_sum + 0.55f * att_pres_sum) * LOSS_ERB_SUBBAND_INV;
    const float presence_missing_loss = (pres_miss_sum * LOSS_ERB_SUBBAND_INV) + 0.40f * pres_miss_max * pres_miss_max;
    const float hf_harsh_loss = (sust_hf_sum * LOSS_ERB_SUBBAND_INV)
        + 0.50f * sust_hf_max * sust_hf_max + 0.65f * (att_hf_sum * LOSS_ERB_SUBBAND_INV);
    const float hf_missing_loss = (sust_hf_miss_sum * LOSS_ERB_SUBBAND_INV)
        + 0.50f * sust_hf_miss_max * sust_hf_miss_max + 0.40f * (att_hf_miss_sum * LOSS_ERB_SUBBAND_INV);

    return 0.22f * sust_erb_loss
        + 0.05f * rel_erb_loss
        + 0.05f * att_erb_loss
        + 0.06f * max_w_abs * max_w_abs
        + 0.65f * sust_invented_max * sust_invented_max
        + 0.22f * presence_erb_loss
        + 0.35f * presence_missing_loss
        + 0.40f * hf_harsh_loss
        + 0.40f * hf_missing_loss;
}

__device__ __forceinline__ float dev_loss_roughness_and_am(
    const GpuAudioFeatures* __restrict__ rf,
    float cand_spec_rough,
    float cand_amp_rough,
    float cand_am_fast,
    float cand_am_slow
) {
    const float spec_rd = fmaxf(cand_spec_rough - rf->spec_roughness * 1.12f - 0.012f, 0.0f);
    const float amp_rd = fmaxf(cand_amp_rough - rf->amp_roughness * 1.12f - 0.008f, 0.0f);
    const float amp_def = (rf->amp_roughness > 0.03f)
        ? fmaxf(rf->amp_roughness * 0.75f - cand_amp_rough, 0.0f)
        : 0.0f;
    const float roughness_loss = 1.5f * spec_rd + 16.0f * spec_rd * spec_rd
        + 1.5f * amp_rd + 16.0f * amp_rd * amp_rd
        + 1.5f * amp_def + 12.0f * amp_def * amp_def;

    const float am_fast_ex = fmaxf(cand_am_fast - rf->am_mod_fast * 1.15f - 0.015f, 0.0f);
    const float am_fast_def = (rf->am_mod_fast > 0.04f)
        ? fmaxf(rf->am_mod_fast * 0.80f - cand_am_fast, 0.0f)
        : 0.0f;
    const float am_fast_loss = 0.75f * am_fast_ex + 6.5f * am_fast_ex * am_fast_ex
        + 1.8f * am_fast_def + 10.0f * am_fast_def * am_fast_def;

    const float am_slow_ex = fmaxf(cand_am_slow - rf->am_mod_slow * 1.15f - 0.015f, 0.0f);
    const float am_slow_def = fmaxf(rf->am_mod_slow * 0.80f - cand_am_slow - 0.012f, 0.0f);
    const float am_slow_loss = 0.70f * am_slow_ex + 5.0f * am_slow_ex * am_slow_ex
        + 1.10f * am_slow_def + 7.5f * am_slow_def * am_slow_def;

    return roughness_loss + am_fast_loss + am_slow_loss;
}

__device__ __forceinline__ float dev_loss_impurity_flatness_acf(
    const GpuAudioFeatures* __restrict__ rf,
    float cand_sub_rumble,
    float cand_interharm,
    float cand_interharm_pk,
    float cand_ef,
    float cand_sf,
    float cand_ebf,
    float cand_sbf,
    float cand_ec,
    float cand_sc,
    float cand_e_acf,
    float cand_s_acf,
    bool fast_f1_loss
) {
    const float sub_ex = fmaxf(cand_sub_rumble - rf->sub_rumble - 0.008f, 0.0f);
    const float inter_ex = fmaxf(cand_interharm - rf->interharm_ratio - 0.020f, 0.0f);
    const float inter_def = fmaxf(rf->interharm_ratio - cand_interharm - 0.025f, 0.0f);
    const float ipeak_ex = fmaxf(cand_interharm_pk - rf->interharm_peak - 0.06f, 0.0f);
    const float impurity_loss = 1.2f * sub_ex + 8.0f * sub_ex * sub_ex
        + 0.85f * inter_ex + 4.5f * inter_ex * inter_ex
        + 0.45f * inter_def + 2.0f * inter_def * inter_def
        + 0.65f * ipeak_ex + 2.4f * ipeak_ex * ipeak_ex;

    const float ef_ex = fmaxf(fabsf(cand_ef - rf->early_flatness) - 0.08f, 0.0f);
    const float sf_ex = fmaxf(fabsf(cand_sf - rf->sust_flatness) - 0.08f, 0.0f);
    const float eb_ex = fmaxf(fabsf(cand_ebf - rf->early_band_flatness) - 0.04f, 0.0f);
    const float sb_ex = fmaxf(fabsf(cand_sbf - rf->sust_band_flatness) - 0.04f, 0.0f);
    const float ec_ex = fmaxf(fabsf(cand_ec - rf->early_crest) - 0.10f, 0.0f);
    const float sc_ex = fmaxf(fabsf(cand_sc - rf->sust_crest) - 0.10f, 0.0f);

    float acf_term = 0.0f;
    if (!fast_f1_loss) {
        const float early_acf_ex = fmaxf(fabsf(cand_e_acf - rf->early_acf) - 0.12f, 0.0f);
        const float sust_acf_ex  = fmaxf(fabsf(cand_s_acf - rf->sust_acf) - 0.12f, 0.0f);
        const float tonal_w = fminf(fmaxf((rf->tonal_strength - 0.25f) / 0.45f, 0.0f), 1.0f);
        float tonal_early_acf_pen = 0.0f;
        if (rf->early_acf > 0.0f || cand_e_acf > 0.0f) {
            const float early_acf_def = fmaxf((rf->early_acf - cand_e_acf) - 0.14f, 0.0f);
            tonal_early_acf_pen = tonal_w * (1.2f * early_acf_def + 4.5f * early_acf_def * early_acf_def);
        }
        float tonal_sust_acf_pen = 0.0f;
        if (rf->sust_acf > 0.0f || cand_s_acf > 0.0f) {
            const float sust_acf_def = fmaxf((rf->sust_acf - cand_s_acf) - 0.14f, 0.0f);
            tonal_sust_acf_pen = tonal_w * (1.2f * sust_acf_def + 4.5f * sust_acf_def * sust_acf_def);
        }
        acf_term = 2.5f * (early_acf_ex * early_acf_ex + sust_acf_ex * sust_acf_ex)
            + 0.45f * (early_acf_ex + sust_acf_ex)
            + tonal_early_acf_pen
            + tonal_sust_acf_pen;
    }

    return impurity_loss
        + 2.8f * (ef_ex * ef_ex + sf_ex * sf_ex)
        + 0.25f * (ef_ex + sf_ex)
        + 0.65f * (eb_ex + sb_ex)
        + 2.8f * (eb_ex * eb_ex + sb_ex * sb_ex)
        + 1.2f * (ec_ex * ec_ex + sc_ex * sc_ex)
        + acf_term;
}

__device__ __forceinline__ float dev_loss_chroma_and_centroid(
    const GpuAudioFeatures* __restrict__ rf,
    const float* cand_chroma,
    float cand_att_c,
    float cand_sust_c,
    float cand_c_drop
) {
    float ref_chroma_norm2 = 0.0f, chroma_dot = 0.0f;
    for (int32_t i = 0; i < 12; ++i) {
        const float rc = __ldg(&rf->chroma_vec[i]);
        ref_chroma_norm2 += rc * rc;
        chroma_dot += rc * cand_chroma[i];
    }
    float chroma_loss = 0.0f;
    if (ref_chroma_norm2 > 0.25f) {
        const float chroma_dist = fminf(fmaxf(1.0f - chroma_dot, 0.0f), 1.0f);
        chroma_loss = 0.85f * chroma_dist + 1.15f * chroma_dist * chroma_dist;
    }
    const float sc_d = (rf->sust_centroid - cand_sust_c) / 1.8f;
    const float ac_d = (rf->att_centroid - cand_att_c) / 1.8f;
    const float cd_d = (rf->centroid_drop - cand_c_drop) / 1.5f;
    return chroma_loss + 0.14f * sc_d * sc_d + 0.10f * ac_d * ac_d + 0.06f * cd_d * cd_d;
}

__device__ __forceinline__ float dev_loss_spectral_smoothness_guards(
    const GpuAudioFeatures* __restrict__ rf,
    float cand_spec_jump,
    float cand_hf_erb_burst,
    float cand_full_erb_burst,
    float cand_up_erb_jump,
    float cand_dc_thump,
    float cand_max_dc_offset,
    float cand_erb_notch,
    float cand_rms_dropout
) {
    const float sj_ex  = fmaxf(cand_spec_jump - rf->max_interior_spec_jump - 0.05f, 0.0f);
    const float hfb_ex = fmaxf(cand_hf_erb_burst - rf->max_interior_hf_erb_burst - 0.020f, 0.0f);
    const float flb_ex = fmaxf(cand_full_erb_burst - rf->max_interior_full_erb_burst - 0.025f, 0.0f);
    const float upj_ex = fmaxf(cand_up_erb_jump - rf->max_interior_up_erb_jump - 0.04f, 0.0f);
    const float dct_ex = fmaxf(cand_dc_thump - rf->max_interior_dc_thump - 0.015f, 0.0f);
    const float dc_ex  = fmaxf(cand_max_dc_offset - rf->max_dc_offset - 0.12f, 0.0f);
    const float en_ex  = fmaxf(cand_erb_notch - rf->max_interior_erb_notch - 0.025f, 0.0f);
    const float rd_ex  = fmaxf(cand_rms_dropout - rf->max_interior_rms_dropout - 0.04f, 0.0f);
    const float rd_scale = 0.35f + 0.65f * fminf(fmaxf((rf->tonal_strength - 0.15f) / 0.20f, 0.0f), 1.0f);
    return 2.4f * sj_ex
        + 3.0f * hfb_ex
        + 3.2f * flb_ex
        + 4.5f * upj_ex + 8.0f * upj_ex * upj_ex
        + 4.5f * en_ex + 8.0f * en_ex * en_ex
        + 8.0f * dct_ex
        + 2.5f * dc_ex + 10.0f * dc_ex * dc_ex
        + (5.0f * rd_ex + 14.0f * rd_ex * rd_ex) * rd_scale;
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
    const bool inc_fine_am = (job.flags & 0x01u) != 0u;
    const bool fast_f1_loss = (job.flags & 0x02u) != 0u;

    float sample_loss = dev_loss_headroom(
        rf, cf->env_peak, cf->raw_peak, cf->raw_rms,
        job.vel_dyn, job.genome_ad, job.genome_gatetimer, job.multispeed
    );

    sample_loss += dev_loss_envelope_core(
        rf, cf->rms, c_nf, cf->gate_frames,
        cf->sust_early_rms, cf->sust_late_rms, cf->rel_rms, cf->rel_late_rms,
        cf->early_decay_curve, cf->early_decay_len
    );

    // Waveform-specific onset envelope & rise timing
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
    sample_loss += 0.16f * onset_env_loss + 0.18f * onset_punch_loss + 0.14f * att_timing_loss;

    // MR-STFT onset spectrogram & click/flux continuity
    float onset_mr_loss = 0.0f, onset_click_loss = 0.0f;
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

    sample_loss += 0.11f * onset_mr_loss + 0.14f * att_seq_loss + 0.10f * onset_click_loss;
    sample_loss += job.static_pitch_loss + dev_loss_early_pitch(rf, cf->early_pitch_dev_st, fast_f1_loss);

    sample_loss += dev_loss_harmonics_and_fine(
        rf, cf->early_harm, cf->sust_harm_early, cf->sust_harm_late,
        cf->sust_harm_flicker, cf->rel_harm, cf->sust_fine_spec
    );
    sample_loss += dev_loss_erb_24(
        rf, cf->att_erb, cf->sust_erb_early, cf->sust_erb_late, cf->rel_erb, job.brightness
    );

    // 16x24 2D-ERB Structural Match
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
        sample_loss += 0.28f * corr_d + 0.65f * corr_d * corr_d
            + 0.45f * spec_delta * spec_delta + 0.65f * sust_band_ex_max * sust_band_ex_max;
    }

    sample_loss += dev_loss_roughness_and_am(
        rf, cf->spec_roughness, cf->amp_roughness, cf->am_mod_fast, cf->am_mod_slow
    );

    if (!fast_f1_loss) {
        const float tick_flux_ex = fmaxf(cf->tick_spec_flux - rf->tick_spec_flux * 1.15f - 0.04f, 0.0f);
        const float tick_flux_def = (rf->tick_spec_flux > 0.08f)
            ? fmaxf(rf->tick_spec_flux * 0.75f - cf->tick_spec_flux, 0.0f)
            : 0.0f;
        sample_loss += 1.8f * tick_flux_ex + 5.5f * tick_flux_ex * tick_flux_ex
            + 1.6f * tick_flux_def + 6.0f * tick_flux_def * tick_flux_def;
    }

    sample_loss += dev_loss_impurity_flatness_acf(
        rf, cf->sub_rumble, cf->interharm_ratio, cf->interharm_peak,
        cf->early_flatness, cf->sust_flatness, cf->early_band_flatness, cf->sust_band_flatness,
        cf->early_crest, cf->sust_crest, cf->early_acf, cf->sust_acf, fast_f1_loss
    );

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
            sample_loss += 0.22f * (bv * bv + be * be * 1.5f + we * we * 1.5f + wd * wd * 0.5f
                + le * le * 1.4f + pe * pe * 1.4f + fe * fe * 2.5f + fs * fs * 0.3f + rate_match);
        }
    }

    sample_loss += dev_loss_chroma_and_centroid(
        rf, cf->chroma_vec, cf->att_centroid, cf->sust_centroid, cf->centroid_drop
    );

    sample_loss += dev_loss_spectral_smoothness_guards(
        rf, cf->max_interior_spec_jump, cf->max_interior_hf_erb_burst,
        cf->max_interior_full_erb_burst, cf->max_interior_up_erb_jump,
        cf->max_interior_dc_thump, cf->max_dc_offset,
        cf->max_interior_erb_notch, cf->max_interior_rms_dropout
    );

    const float spike_ex        = fmaxf(cf->max_interior_spike - rf->max_interior_spike - 0.05f, 0.0f);
    const float step_max_ex     = fmaxf(cf->max_interior_step - rf->max_interior_step - 0.07f, 0.0f);
    const float step_mean_ex    = fmaxf(cf->mean_interior_step - rf->mean_interior_step - 0.03f, 0.0f);
    const float hf_burst_ex     = fmaxf(cf->max_interior_hf_burst - rf->max_interior_hf_burst - 0.12f, 0.0f);
    const float sample_click_ex = fmaxf(cf->max_interior_sample_click - rf->max_interior_sample_click - 0.35f, 0.0f);
    const float hf_burst_scale  = fminf(fmaxf((rf->tonal_strength - 0.15f) / 0.20f, 0.0f), 1.0f);
    sample_loss += 1.2f * spike_ex
        + 0.8f * step_max_ex
        + 0.35f * step_mean_ex
        + (0.9f * hf_burst_ex + 0.45f * sample_click_ex) * hf_burst_scale;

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
