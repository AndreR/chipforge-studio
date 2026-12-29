use super::eval::{
    build_gpu_note_job_with_filter, canonicalize_dead_vibrato, clear_vibrato,
    cuda_should_batch_note_jobs, eval_population_cached, eval_population_cached_ex,
    max_rendered_note_frames, try_eval_note_losses_cuda,
    try_render_note_features_cuda_with_flags, try_upload_ref_handle,
};
use super::seeds::{
    clamp_cmd_setsr_invariant, generate_analytical_seeds_ex, set_wt_rows, set_wt_rows_with_loop,
};
use super::*;

#[inline]
fn select_reanchor_branch(
    cur_genome: &SidGenome,
    restart_best_loss: f32,
    restart_best_genome: SidGenome,
    top_branches: &[(f32, SidGenome)],
    reanchor_idx: usize,
    voices_mode: i32,
    multispeed: i32,
) -> Option<(f32, SidGenome)> {
    select_reanchor_candidate(
        cur_genome,
        restart_best_loss,
        &restart_best_genome,
        top_branches,
        reanchor_idx,
        |g| genome_cache_key(g, voices_mode, multispeed),
    )
}

#[inline]
pub(super) fn cuda_sa_target_notes() -> usize {
    static TARGET: std::sync::OnceLock<usize> = std::sync::OnceLock::new();
    *TARGET.get_or_init(|| {
        std::env::var("CHIPFORGE_CUDA_SA_TARGET")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
            .unwrap_or(1024)
    })
}

#[inline]
pub(super) fn cuda_sa_batch_params(
    n_active: usize,
    pop: usize,
    n_samples: usize,
    plateau_patience: usize,
) -> (usize, usize) {
    let base_pop = pop.max(8);
    let per_step_base_notes = n_active
        .max(1)
        .saturating_mul(base_pop)
        .saturating_mul(n_samples.max(1));
    let target = cuda_sa_target_notes();
    let max_mult = if pop <= 1 { 8usize } else { 6usize };
    let mult = ((target + per_step_base_notes / 2) / per_step_base_notes.max(1)).clamp(1, max_mult);
    let cands_per_restart = base_pop * mult;
    let raw_adv = if pop <= 1 {
        (cands_per_restart / 2).max(1)
    } else {
        mult
    };
    let max_adv = (plateau_patience / 4).max(1);
    let step_advance = raw_adv.min(max_adv).max(1);
    (cands_per_restart, step_advance)
}

#[inline]
pub(super) fn record_top_candidate(
    top: &mut Vec<(f32, SidGenome)>,
    loss: f32,
    genome: SidGenome,
    cap: usize,
    voices_mode: i32,
    multispeed: i32,
) {
    let key = genome_cache_key(&genome, voices_mode, multispeed);
    if let Some(pos) = top
        .iter()
        .position(|(_, g)| genome_cache_key(g, voices_mode, multispeed) == key)
    {
        if loss < top[pos].0 {
            top[pos] = (loss, genome);
        }
    } else if top.len() < cap {
        top.push((loss, genome));
    } else if let Some((max_i, &(max_l, _))) = top
        .iter()
        .enumerate()
        .max_by(|a, b| a.1 .0.total_cmp(&b.1 .0))
    {
        if loss < max_l {
            top[max_i] = (loss, genome);
        }
    }
}

#[inline]
pub(super) fn crossover_genomes(
    a: &SidGenome,
    b: &SidGenome,
    rng: &mut SmallRng,
    multispeed: i32,
) -> SidGenome {
    let (wt_src, env_src) = if rng.random_bool(0.5) { (a, b) } else { (b, a) };
    let mut child = *env_src;
    child.wt_len = wt_src.wt_len;
    child.wt_loop = wt_src.wt_loop;
    child.wt_wave = wt_src.wt_wave;
    child.wt_note = wt_src.wt_note;
    child.gatetimer = wt_src.gatetimer;
    child.firstwave = wt_src.firstwave;
    child.pt_init = wt_src.pt_init;
    child.pt_att_ticks = wt_src.pt_att_ticks;
    child.pt_att_delta = wt_src.pt_att_delta;
    child.pt_lfo_ticks = wt_src.pt_lfo_ticks;
    child.pt_lfo_speed = wt_src.pt_lfo_speed;
    child.pt_len = wt_src.pt_len;
    child.pt_loop = wt_src.pt_loop;
    child.pt_l = wt_src.pt_l;
    child.pt_r = wt_src.pt_r;
    child.ring_mod_ratio = wt_src.ring_mod_ratio;
    child.mod_ratio_end = wt_src.mod_ratio_end;
    child.mod_sweep_ticks = wt_src.mod_sweep_ticks;
    sanitize_pulsetable(&mut child);
    enforce_nohr_noise_invariant(&mut child, multispeed.max(0));
    clamp_cmd_setsr_invariant(&mut child);
    child
}

#[allow(clippy::too_many_arguments)]
#[inline]
fn pbt_breed_replacement(
    donor_a: &SidGenome,
    donor_b: Option<&SidGenome>,
    rng: &mut SmallRng,
    pbt_temp: f64,
    multispeed: i32,
    opts: &SearchOptions,
) -> SidGenome {
    let crossed = if let Some(other) = donor_b {
        crossover_genomes(donor_a, other, rng, multispeed)
    } else {
        *donor_a
    };
    mutate_genome_ex(&crossed, rng, pbt_temp, multispeed, opts)
}

#[inline]
fn pbt_temp_for_step(step_i: usize, steps_per_restart: usize) -> f64 {
    (1.0 - (step_i as f64) / (steps_per_restart.max(1) as f64)).max(0.25)
}

pub(super) struct SaRestartContext<'a> {
    pub(super) seed_genome: &'a SidGenome,
    pub(super) steps_per_restart: usize,
    pub(super) plateau_patience: usize,
    pub(super) pop: usize,
    pub(super) p_wild: f64,
    pub(super) samples: &'a [NoteSample],
    pub(super) ref_feats: &'a [AudioFeatures],
    pub(super) fast_samples: &'a [NoteSample],
    pub(super) fast_ref_feats: &'a [AudioFeatures],
    pub(super) section_filter: Option<&'a FilterSpec>,
    pub(super) voices_mode: i32,
    pub(super) multispeed: i32,
    pub(super) brightness: f32,
    pub(super) renderer: &'a FastGt2SidRenderer,
    pub(super) opts: &'a SearchOptions,
    pub(super) aa_decimation: bool,
}

pub(super) fn run_sa_restart(
    r_seed_loss: f32,
    r_seed: SidGenome,
    rng: &mut SmallRng,
    eval_cache: &mut HashMap<GenomeCacheKey, f32>,
    mut new_entries: Option<&mut Vec<(GenomeCacheKey, f32)>>,
    mut top_local: Option<&mut Vec<(f32, SidGenome)>>,
    ctx: &SaRestartContext<'_>,
) -> (f32, SidGenome) {
    let SaRestartContext {
        seed_genome,
        steps_per_restart,
        plateau_patience,
        pop,
        p_wild,
        samples,
        ref_feats,
        fast_samples,
        fast_ref_feats,
        section_filter,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        opts,
        aa_decimation,
    } = *ctx;
    let mut cur_genome = r_seed;
    let mut cur_loss = r_seed_loss;
    let mut cur_f1_loss: Option<f32> = None;
    let mut best_f1_window: Option<(f32, SidGenome)> = None;
    let mut restart_best_loss = cur_loss;
    let mut plateau_best_loss = cur_loss;
    let mut sig_best_loss = cur_loss;
    let mut restart_best_genome = cur_genome;
    let mut no_improve = 0usize;
    let mut no_sig_improve = 0usize;
    let mut reanchor_count = 0usize;
    let mut last_reanchor_no_improve = 0usize;
    let reanchor_interval = (plateau_patience / 2).max(6);
    let (_, explore_steps, sig_patience) = sa_patience_params(steps_per_restart);
    let mut branch_archive: Vec<(f32, SidGenome)> = Vec::with_capacity(6);
    record_top_candidate(&mut branch_archive, cur_loss, cur_genome, 6, voices_mode, multispeed);
    if let Some(ref mut top) = top_local {
        record_top_candidate(top, cur_loss, cur_genome, 6, voices_mode, multispeed);
    }

    let use_cuda_multi = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());
    let (eff_pop, step_advance) = if use_cuda_multi {
        let base_pop = pop.max(8);
        let n_s = samples.len().max(1);
        let target_single = (cuda_sa_target_notes() / 2).max(256);
        let mult = ((target_single + (base_pop * n_s) / 2) / (base_pop * n_s)).clamp(1, 8);
        let ep = base_pop * mult;
        let raw_adv = if pop <= 1 { (ep / 2).max(1) } else { mult };
        let sa = raw_adv.min((plateau_patience / 4).max(1)).max(1);
        (ep, sa)
    } else {
        (pop, 1usize)
    };
    let base_one_hop = pop.max(8).min(eff_pop);
    let mut fast_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
    let ref_has_vib = ref_feats.iter().any(|rf| rf.sust_vib_cents >= 4.0);

    let mut step_i = 0usize;
    while step_i < steps_per_restart {
        let is_f2_step = ref_has_vib || step_i.is_multiple_of(6) || (step_i + step_advance >= steps_per_restart);
        let temp = (1.0 - (step_i as f64) / (steps_per_restart.max(1) as f64)).max(0.20);
        if is_f2_step {
            let f1_win_g = best_f1_window.take().map(|(_, g)| g);
            let need_cur_f2 = cur_f1_loss.take().is_some() || cur_loss.is_infinite();
            let (cand_genome, loss) = if eff_pop <= 1 {
                let mut eval_f2_one = |g: &SidGenome| -> f32 {
                    let ck = genome_cache_key(g, voices_mode, multispeed);
                    if let Some(&v) = eval_cache.get(&ck) {
                        v
                    } else {
                        let v = eval_single_genome_ms_ex(
                            g,
                            samples,
                            ref_feats,
                            section_filter,
                            voices_mode,
                            multispeed,
                            brightness,
                            renderer,
                            aa_decimation,
                            false,
                        );
                        eval_cache.insert(ck.clone(), v);
                        if let Some(ref mut log) = new_entries {
                            log.push((ck, v));
                        }
                        v
                    }
                };
                if need_cur_f2 {
                    cur_loss = eval_f2_one(&cur_genome);
                }
                let cand = if p_wild > 0.0 && rng.random::<f64>() < p_wild {
                    generate_random_genome(rng, seed_genome, multispeed, opts)
                } else {
                    mutate_genome_ex(&cur_genome, rng, temp, multispeed, opts)
                };
                let mut best_l = eval_f2_one(&cand);
                let mut best_g = cand;
                if let Some(fg) = f1_win_g {
                    let fl = eval_f2_one(&fg);
                    if fl < best_l {
                        best_l = fl;
                        best_g = fg;
                    }
                }
                (best_g, best_l)
            } else {
                let mut pop_cands = Vec::with_capacity(eff_pop + 2);
                for m_idx in 0..eff_pop {
                    let cand = if p_wild > 0.0 && rng.random::<f64>() < p_wild {
                        generate_random_genome(rng, seed_genome, multispeed, opts)
                    } else if use_cuda_multi && m_idx >= base_one_hop && (m_idx & 1) == 1 {
                        let parent = pop_cands[m_idx % base_one_hop];
                        mutate_genome_ex(&parent, rng, (temp * 0.85).max(0.20), multispeed, opts)
                    } else {
                        mutate_genome_ex(&cur_genome, rng, temp, multispeed, opts)
                    };
                    pop_cands.push(cand);
                }
                if let Some(fg) = f1_win_g {
                    pop_cands.push(fg);
                }
                if need_cur_f2 {
                    pop_cands.push(cur_genome);
                }
                let res = eval_population_cached_ex(
                    &pop_cands,
                    eval_cache,
                    new_entries.as_deref_mut(),
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decimation,
                    should_use_rayon(opts.max_inner_threads),
                    false,
                );
                if need_cur_f2 {
                    cur_loss = eval_cache[&genome_cache_key(&cur_genome, voices_mode, multispeed)];
                }
                res
            };

            if let Some(ref mut top) = top_local {
                record_top_candidate(top, loss, cand_genome, 6, voices_mode, multispeed);
            }

            record_top_candidate(&mut branch_archive, loss, cand_genome, 6, voices_mode, multispeed);
            if loss < restart_best_loss {
                restart_best_loss = loss;
                restart_best_genome = cand_genome;
            }
            if loss < plateau_best_loss - 1e-4 {
                plateau_best_loss = loss;
                no_improve = 0;
            } else {
                no_improve += step_advance;
            }
            if loss < sig_best_loss - 0.002 {
                sig_best_loss = loss;
                no_sig_improve = 0;
            } else {
                no_sig_improve += step_advance;
            }

            let diff = ((loss - cur_loss) as f64).max(0.0);
            if loss <= cur_loss || rng.random::<f64>() < (-diff / (0.012 * temp)).exp() {
                cur_genome = cand_genome;
                cur_loss = loss;
            }
        } else {
            let (cand_genome, f1_loss, cur_f1_l) = if eff_pop <= 1 {
                let c_f1 = if let Some(v) = cur_f1_loss {
                    v
                } else {
                    let cur_ck = genome_cache_key(&cur_genome, voices_mode, multispeed);
                    if let Some(&v) = fast_cache.get(&cur_ck) {
                        v
                    } else {
                        let v = eval_single_genome_ms_ex(
                            &cur_genome,
                            fast_samples,
                            fast_ref_feats,
                            section_filter,
                            voices_mode,
                            multispeed,
                            brightness,
                            renderer,
                            false,
                            true,
                        );
                        fast_cache.insert(cur_ck, v);
                        v
                    }
                };
                cur_f1_loss = Some(c_f1);
                let cand = if p_wild > 0.0 && rng.random::<f64>() < p_wild {
                    generate_random_genome(rng, seed_genome, multispeed, opts)
                } else {
                    mutate_genome_ex(&cur_genome, rng, temp, multispeed, opts)
                };
                let ck = genome_cache_key(&cand, voices_mode, multispeed);
                let l = if let Some(&v) = fast_cache.get(&ck) {
                    v
                } else {
                    let v = eval_single_genome_ms_ex(
                        &cand,
                        fast_samples,
                        fast_ref_feats,
                        section_filter,
                        voices_mode,
                        multispeed,
                        brightness,
                        renderer,
                        false,
                        true,
                    );
                    fast_cache.insert(ck, v);
                    v
                };
                (cand, l, c_f1)
            } else {
                let mut pop_cands = Vec::with_capacity(eff_pop + 1);
                for m_idx in 0..eff_pop {
                    let cand = if p_wild > 0.0 && rng.random::<f64>() < p_wild {
                        generate_random_genome(rng, seed_genome, multispeed, opts)
                    } else if use_cuda_multi && m_idx >= base_one_hop && (m_idx & 1) == 1 {
                        let parent = pop_cands[m_idx % base_one_hop];
                        mutate_genome_ex(&parent, rng, (temp * 0.85).max(0.20), multispeed, opts)
                    } else {
                        mutate_genome_ex(&cur_genome, rng, temp, multispeed, opts)
                    };
                    pop_cands.push(cand);
                }
                if cur_f1_loss.is_none() {
                    pop_cands.push(cur_genome);
                }
                let _ = eval_population_cached_ex(
                    &pop_cands,
                    &mut fast_cache,
                    None,
                    fast_samples,
                    fast_ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    false,
                    should_use_rayon(opts.max_inner_threads),
                    true,
                );
                let c_f1 = if let Some(v) = cur_f1_loss {
                    v
                } else {
                    let v = fast_cache[&genome_cache_key(&cur_genome, voices_mode, multispeed)];
                    cur_f1_loss = Some(v);
                    v
                };
                let mut best_g = pop_cands[0];
                let mut best_l = fast_cache[&genome_cache_key(&best_g, voices_mode, multispeed)];
                for &cg in &pop_cands[1..eff_pop] {
                    let l = fast_cache[&genome_cache_key(&cg, voices_mode, multispeed)];
                    if l < best_l {
                        best_l = l;
                        best_g = cg;
                    }
                }
                (best_g, best_l, c_f1)
            };

            let had_f1_best = best_f1_window.is_some();
            let f1_improved = best_f1_window.as_ref().is_some_and(|&(bl, _)| f1_loss < bl - 1e-4);
            let f1_sig = best_f1_window.as_ref().is_some_and(|&(bl, _)| f1_loss < bl - 0.002);
            if best_f1_window.as_ref().is_none_or(|&(bl, _)| f1_loss < bl) {
                best_f1_window = Some((f1_loss, cand_genome));
            }
            let diff = ((f1_loss - cur_f1_l) as f64).max(0.0);
            if f1_loss <= cur_f1_l || rng.random::<f64>() < (-diff / (0.012 * temp)).exp() {
                cur_genome = cand_genome;
                cur_f1_loss = Some(f1_loss);
            }
            if had_f1_best {
                if f1_improved {
                    no_improve = 0;
                } else {
                    no_improve += step_advance;
                }
                if f1_sig {
                    no_sig_improve = 0;
                } else {
                    no_sig_improve += step_advance;
                }
            }
        }
        if no_improve >= plateau_patience || (step_i >= explore_steps && no_sig_improve >= sig_patience) {
            break;
        }
        if no_improve == 0 {
            last_reanchor_no_improve = 0;
        } else if no_improve >= last_reanchor_no_improve + reanchor_interval {
            last_reanchor_no_improve = no_improve;
            if let Some((ra_loss, ra_genome)) = select_reanchor_branch(
                &cur_genome,
                restart_best_loss,
                restart_best_genome,
                top_local.as_deref().unwrap_or(&branch_archive),
                reanchor_count,
                voices_mode,
                multispeed,
            ) {
                cur_genome = ra_genome;
                cur_loss = ra_loss;
            } else {
                // Macro-perturbation when cur_genome is already restart_best with no distinct branch.
                let m1 = mutate_genome_ex(&cur_genome, rng, 1.0, multispeed, opts);
                cur_genome = mutate_genome_ex(&m1, rng, 1.0, multispeed, opts);
                cur_loss = f32::INFINITY;
            }
            cur_f1_loss = None;
            best_f1_window = None;
            reanchor_count += 1;
        }
        step_i += step_advance;
    }

    if let Some((_, f1_g)) = best_f1_window.take() {
        let ck = genome_cache_key(&f1_g, voices_mode, multispeed);
        let v = if let Some(&cached) = eval_cache.get(&ck) {
            cached
        } else {
            let v = eval_single_genome_ms_ex(
                &f1_g,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                aa_decimation,
                false,
            );
            eval_cache.insert(ck.clone(), v);
            if let Some(ref mut log) = new_entries {
                log.push((ck, v));
            }
            v
        };
        if v < restart_best_loss {
            restart_best_genome = f1_g;
        }
        if let Some(ref mut top) = top_local {
            record_top_candidate(top, v, f1_g, 6, voices_mode, multispeed);
        }
    }

    let best_ck = genome_cache_key(&restart_best_genome, voices_mode, multispeed);
    let restart_best_loss = if let Some(&v) = eval_cache.get(&best_ck) {
        v
    } else {
        let v = eval_single_genome_ms_ex(
            &restart_best_genome,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decimation,
            false,
        );
        eval_cache.insert(best_ck.clone(), v);
        if let Some(ref mut log) = new_entries {
            log.push((best_ck, v));
        }
        v
    };
    if let Some(top) = top_local {
        for (tl, tg) in top.iter_mut() {
            let ck = genome_cache_key(tg, voices_mode, multispeed);
            if let Some(&v) = eval_cache.get(&ck) {
                *tl = v;
            }
        }
    }

    (restart_best_loss, restart_best_genome)
}

#[inline]
pub(super) fn report_worker_top_losses(
    step: usize,
    total_steps: usize,
    temp: f64,
    losses: impl Iterator<Item = f32>,
) {
    let mut top_buf = [f32::INFINITY; 8];
    let mut top_n = 0usize;
    for l in losses {
        if !l.is_finite() {
            continue;
        }
        if top_n < 8 {
            top_buf[top_n] = l;
            top_n += 1;
            let mut j = top_n - 1;
            while j > 0 && top_buf[j] < top_buf[j - 1] {
                top_buf.swap(j, j - 1);
                j -= 1;
            }
        } else if l < top_buf[7] {
            top_buf[7] = l;
            let mut j = 7;
            while j > 0 && top_buf[j] < top_buf[j - 1] {
                top_buf.swap(j, j - 1);
                j -= 1;
            }
        }
    }
    report_worker_detail(step, total_steps, temp, &top_buf[..top_n]);
}

type LockstepRestartResult = Vec<(f32, SidGenome, Vec<(f32, SidGenome)>)>;

#[allow(clippy::too_many_arguments)]
pub(super) fn run_sa_restarts_lockstep_cuda(
    starts: Vec<(f32, SidGenome, SmallRng)>,
    seed_genome: &SidGenome,
    steps_per_restart: usize,
    plateau_patience: usize,
    pop: usize,
    p_wild: f64,
    eval_cache: &mut HashMap<GenomeCacheKey, f32>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    fast_samples: &[NoteSample],
    fast_ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    aa_decimation: bool,
    use_par: bool,
    collect_top_k: bool,
) -> LockstepRestartResult {
    struct RestartState {
        cur_genome: SidGenome,
        cur_loss: f32,
        cur_f1_loss: Option<f32>,
        best_f1_cand: Option<(f32, SidGenome)>,
        restart_best_loss: f32,
        plateau_best_loss: f32,
        sig_best_loss: f32,
        restart_best_genome: SidGenome,
        no_improve: usize,
        no_sig_improve: usize,
        reanchor_count: usize,
        last_reanchor_no_improve: usize,
        active: bool,
        rng: SmallRng,
        top_local: Vec<(f32, SidGenome)>,
    }

    let mut states: Vec<RestartState> = starts
        .into_iter()
        .map(|(r_loss, r_seed, rng)| {
            let mut top_local = Vec::with_capacity(6);
            record_top_candidate(&mut top_local, r_loss, r_seed, 6, voices_mode, multispeed);
            RestartState {
                cur_genome: r_seed,
                cur_loss: r_loss,
                cur_f1_loss: None,
                best_f1_cand: None,
                restart_best_loss: r_loss,
                plateau_best_loss: r_loss,
                sig_best_loss: r_loss,
                restart_best_genome: r_seed,
                no_improve: 0,
                no_sig_improve: 0,
                reanchor_count: 0,
                last_reanchor_no_improve: 0,
                active: true,
                rng,
                top_local,
            }
        })
        .collect();

    let n_r = states.len();
    let funnel_enabled = n_r >= 6;
    let (cp_steps, recent_improve_grace) = funnel_checkpoints(steps_per_restart);
    let mut next_cp = 0usize;

    let (_, explore_steps, sig_patience) = sa_patience_params(steps_per_restart);
    let base_pop = pop.max(8);
    let mut fast_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
    let ref_has_vib = ref_feats.iter().any(|rf| rf.sust_vib_cents >= 4.0);
    let mut step_i = 0usize;
    while step_i < steps_per_restart {
        let hit_cp = funnel_enabled && next_cp < cp_steps.len() && step_i >= cp_steps[next_cp];
        if hit_cp {
            let mut verify_bests: Vec<SidGenome> = Vec::with_capacity(states.len() * 2);
            for s in states.iter().filter(|s| s.active) {
                verify_bests.push(s.restart_best_genome);
                if let Some((_, f1_g)) = s.best_f1_cand {
                    verify_bests.push(f1_g);
                }
            }
            if !verify_bests.is_empty() {
                let _ = eval_population_cached_ex(
                    &verify_bests,
                    eval_cache,
                    None,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decimation,
                    use_par,
                    false,
                );
                for st in states.iter_mut().filter(|s| s.active) {
                    let mut best_l =
                        eval_cache[&genome_cache_key(&st.restart_best_genome, voices_mode, multispeed)];
                    let mut best_g = st.restart_best_genome;
                    if let Some((_, f1_g)) = st.best_f1_cand.take() {
                        let f1_l = eval_cache[&genome_cache_key(&f1_g, voices_mode, multispeed)];
                        if f1_l < best_l {
                            best_l = f1_l;
                            best_g = f1_g;
                        }
                    }
                    st.restart_best_loss = best_l;
                    st.restart_best_genome = best_g;
                }
            }
            let active_losses: Vec<(usize, f32, usize)> = states
                .iter()
                .enumerate()
                .filter(|(_, s)| s.active)
                .map(|(i, s)| (i, s.restart_best_loss, s.no_improve))
                .collect();
            let (donors, laggards) = select_funnel_laggards(&active_losses, recent_improve_grace);
            if next_cp < 2 {
                // Early/mid phase (30%, 50%): PBT-Replace lagging restarts with mutated/crossed top donors.
                let donor_snapshots: Vec<(f32, SidGenome)> = donors
                    .iter()
                    .map(|&di| (states[di].restart_best_loss, states[di].restart_best_genome))
                    .collect();
                let mut replaced_genomes: Vec<(usize, SidGenome)> = Vec::with_capacity(laggards.len());
                let pbt_temp = pbt_temp_for_step(step_i, steps_per_restart);
                for (li_pos, &idx) in laggards.iter().enumerate() {
                    if donor_snapshots.is_empty() {
                        break;
                    }
                    let base_d = &donor_snapshots[li_pos % donor_snapshots.len()].1;
                    let other_d = (donor_snapshots.len() >= 2)
                        .then(|| &donor_snapshots[(li_pos + 1) % donor_snapshots.len()].1);
                    let st = &mut states[idx];
                    let mutated =
                        pbt_breed_replacement(base_d, other_d, &mut st.rng, pbt_temp, multispeed, opts);
                    replaced_genomes.push((idx, mutated));
                }
                if !replaced_genomes.is_empty() {
                    let g_list: Vec<SidGenome> = replaced_genomes.iter().map(|&(_, g)| g).collect();
                    let _ = eval_population_cached_ex(
                        &g_list,
                        eval_cache,
                        None,
                        samples,
                        ref_feats,
                        section_filter,
                        voices_mode,
                        multispeed,
                        brightness,
                        renderer,
                        aa_decimation,
                        use_par,
                        false,
                    );
                    for (idx, new_g) in replaced_genomes {
                        let new_l = eval_cache[&genome_cache_key(&new_g, voices_mode, multispeed)];
                        let st = &mut states[idx];
                        st.cur_genome = new_g;
                        st.cur_loss = new_l;
                        st.cur_f1_loss = None;
                        st.best_f1_cand = None;
                        st.restart_best_genome = new_g;
                        st.restart_best_loss = new_l;
                        st.plateau_best_loss = new_l;
                        st.sig_best_loss = new_l;
                        st.no_improve = 0;
                        st.no_sig_improve = 0;
                        st.last_reanchor_no_improve = 0;
                        record_top_candidate(&mut st.top_local, new_l, new_g, 6, voices_mode, multispeed);
                    }
                }
            } else {
                // Late phase (70%): Prune lagging restarts so finalists get larger cands_per_r batches.
                for idx in laggards {
                    states[idx].active = false;
                }
            }
            next_cp += 1;
        }

        let temp = (1.0 - (step_i as f64) / (steps_per_restart.max(1) as f64)).max(0.20);
        let n_active = states.iter().filter(|s| s.active).count();
        if n_active == 0 {
            break;
        }
        let sub_stage = if !funnel_enabled || next_cp >= 2 {
            SUBSTAGE_FUNNEL_S3
        } else if next_cp >= 1 {
            SUBSTAGE_FUNNEL_S2
        } else {
            SUBSTAGE_FUNNEL_S1
        };
        let sub_pct = ((step_i * 100) / steps_per_restart.max(1)).min(99) as u8;
        let cur_best_l = states
            .iter()
            .map(|s| s.restart_best_loss)
            .fold(f32::INFINITY, f32::min);
        report_subprogress(
            sub_stage,
            sub_pct,
            n_active.min(255) as u8,
            n_r.min(255) as u8,
            cur_best_l,
        );
        report_worker_top_losses(
            step_i + 1,
            steps_per_restart,
            temp,
            states.iter().filter(|s| s.active).map(|s| s.restart_best_loss),
        );
        if opts.target_loss > 0.0 && cur_best_l.is_finite() && cur_best_l <= opts.target_loss {
            break;
        }
        let (cands_per_r, step_advance) =
            cuda_sa_batch_params(n_active, pop, samples.len(), plateau_patience);
        let is_f2_step = ref_has_vib
            || step_i.is_multiple_of(6)
            || hit_cp
            || (step_i + step_advance >= steps_per_restart);

        let donor_snapshot: Vec<(usize, f32, SidGenome)> = states
            .iter()
            .enumerate()
            .filter(|(_, s)| s.active)
            .map(|(i, s)| (i, s.restart_best_loss, s.restart_best_genome))
            .collect();

        let mut active_indices: Vec<usize> = Vec::with_capacity(n_active);
        let mut flat_cands: Vec<SidGenome> = Vec::with_capacity(n_active * cands_per_r);
        let mut local_cands: Vec<SidGenome> = Vec::with_capacity(cands_per_r);
        let mut extra_eval: Vec<SidGenome> = Vec::with_capacity(n_active * 2);

        for (r_i, st) in states.iter_mut().enumerate() {
            if !st.active {
                continue;
            }
            active_indices.push(r_i);
            // Island separation: even restarts explore independently; odd restarts use strict donor crossover.
            let better_donors: Vec<SidGenome> = if (r_i & 1) == 1 {
                donor_snapshot
                    .iter()
                    .filter(|&&(di, dl, _)| di != r_i && dl < st.restart_best_loss - 1e-4)
                    .map(|&(_, _, dg)| dg)
                    .collect()
            } else {
                Vec::new()
            };
            local_cands.clear();
            for m_idx in 0..cands_per_r {
                let cand = if p_wild > 0.0 && st.rng.random::<f64>() < p_wild {
                    generate_random_genome(&mut st.rng, seed_genome, multispeed, opts)
                } else if n_active >= 2
                    && !better_donors.is_empty()
                    && st.rng.random::<f64>() < 0.10
                {
                    let donor = better_donors[st.rng.random_range(0..better_donors.len())];
                    let child = crossover_genomes(&st.cur_genome, &donor, &mut st.rng, multispeed);
                    if st.rng.random_bool(0.5) {
                        mutate_genome_ex(&child, &mut st.rng, (temp * 0.65).max(0.20), multispeed, opts)
                    } else {
                        child
                    }
                } else if m_idx >= base_pop && (m_idx & 1) == 1 {
                    let parent = local_cands[m_idx % base_pop];
                    mutate_genome_ex(&parent, &mut st.rng, (temp * 0.85).max(0.20), multispeed, opts)
                } else {
                    mutate_genome_ex(&st.cur_genome, &mut st.rng, temp, multispeed, opts)
                };
                local_cands.push(cand);
            }
            flat_cands.extend_from_slice(&local_cands);
            if is_f2_step {
                if let Some((_, f1_g)) = st.best_f1_cand {
                    extra_eval.push(f1_g);
                }
                if st.cur_f1_loss.is_some() || st.cur_loss.is_infinite() {
                    extra_eval.push(st.cur_genome);
                }
            } else if st.cur_f1_loss.is_none() {
                extra_eval.push(st.cur_genome);
            }
        }

        // Evaluate all active restarts' expanded proposals together in ONE micro-batched GPU launch!
        // Inner exploration steps use fast Tier-F1 (and 1-pitch when divergence < 0.08);
        // every K=6 steps, funnel cuts, and final step verify full Tier-F2 across all pitches
        // without contaminating F2 best/plateau/local archives with F1 scores.
        let mut all_batch_cands = Vec::with_capacity(flat_cands.len() + extra_eval.len());
        all_batch_cands.extend_from_slice(&flat_cands);
        all_batch_cands.extend_from_slice(&extra_eval);

        let step_cache: &HashMap<GenomeCacheKey, f32> = if is_f2_step {
            let _ = eval_population_cached_ex(
                &all_batch_cands,
                eval_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                aa_decimation,
                use_par,
                false,
            );
            &*eval_cache
        } else {
            let _ = eval_population_cached_ex(
                &all_batch_cands,
                &mut fast_cache,
                None,
                fast_samples,
                fast_ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                false,
                use_par,
                true,
            );
            &fast_cache
        };

        for (chunk_idx, &r_i) in active_indices.iter().enumerate() {
            let base = chunk_idx * cands_per_r;
            let slice = &flat_cands[base..base + cands_per_r];
            let mut cand_genome = slice[0];
            let mut loss = step_cache[&genome_cache_key(&cand_genome, voices_mode, multispeed)];
            for &cg in &slice[1..] {
                let l = step_cache[&genome_cache_key(&cg, voices_mode, multispeed)];
                if l < loss {
                    loss = l;
                    cand_genome = cg;
                }
            }

            let st = &mut states[r_i];
            if is_f2_step {
                if st.cur_f1_loss.take().is_some() || st.cur_loss.is_infinite() {
                    st.cur_loss = step_cache[&genome_cache_key(&st.cur_genome, voices_mode, multispeed)];
                }
                if let Some((_, f1_g)) = st.best_f1_cand.take() {
                    let f1_f2_l = step_cache[&genome_cache_key(&f1_g, voices_mode, multispeed)];
                    if f1_f2_l < loss {
                        loss = f1_f2_l;
                        cand_genome = f1_g;
                    }
                }
                record_top_candidate(
                    &mut st.top_local,
                    loss,
                    cand_genome,
                    6,
                    voices_mode,
                    multispeed,
                );
                if loss < st.restart_best_loss {
                    st.restart_best_loss = loss;
                    st.restart_best_genome = cand_genome;
                }
                if loss < st.plateau_best_loss - 1e-4 {
                    st.plateau_best_loss = loss;
                    st.no_improve = 0;
                } else {
                    st.no_improve += step_advance;
                }
                if loss < st.sig_best_loss - 0.002 {
                    st.sig_best_loss = loss;
                    st.no_sig_improve = 0;
                } else {
                    st.no_sig_improve += step_advance;
                }

                let diff = ((loss - st.cur_loss) as f64).max(0.0);
                if loss <= st.cur_loss || st.rng.random::<f64>() < (-diff / (0.012 * temp)).exp() {
                    st.cur_genome = cand_genome;
                    st.cur_loss = loss;
                }
            } else {
                let cur_f1_l = st
                    .cur_f1_loss
                    .unwrap_or_else(|| step_cache[&genome_cache_key(&st.cur_genome, voices_mode, multispeed)]);
                let had_f1_best = st.best_f1_cand.is_some();
                let f1_improved = st.best_f1_cand.as_ref().is_some_and(|&(bl, _)| loss < bl - 1e-4);
                let f1_sig = st.best_f1_cand.as_ref().is_some_and(|&(bl, _)| loss < bl - 0.002);
                if st.best_f1_cand.as_ref().is_none_or(|&(bl, _)| loss < bl) {
                    st.best_f1_cand = Some((loss, cand_genome));
                }
                let diff = ((loss - cur_f1_l) as f64).max(0.0);
                if loss <= cur_f1_l || st.rng.random::<f64>() < (-diff / (0.012 * temp)).exp() {
                    st.cur_genome = cand_genome;
                    st.cur_f1_loss = Some(loss);
                }
                if had_f1_best {
                    if f1_improved {
                        st.no_improve = 0;
                    } else {
                        st.no_improve += step_advance;
                    }
                    if f1_sig {
                        st.no_sig_improve = 0;
                    } else {
                        st.no_sig_improve += step_advance;
                    }
                }
            }
            let reanchor_interval = (plateau_patience / 2).max(6);
            if st.no_improve >= plateau_patience
                || (step_i >= explore_steps && st.no_sig_improve >= sig_patience)
            {
                st.active = false;
            } else if st.no_improve == 0 {
                st.last_reanchor_no_improve = 0;
            } else if st.no_improve >= st.last_reanchor_no_improve + reanchor_interval {
                st.last_reanchor_no_improve = st.no_improve;
                if let Some((ra_loss, ra_genome)) = select_reanchor_branch(
                    &st.cur_genome,
                    st.restart_best_loss,
                    st.restart_best_genome,
                    &st.top_local,
                    st.reanchor_count,
                    voices_mode,
                    multispeed,
                ) {
                    st.cur_genome = ra_genome;
                    st.cur_loss = ra_loss;
                } else {
                    let m1 = mutate_genome_ex(&st.cur_genome, &mut st.rng, 1.0, multispeed, opts);
                    st.cur_genome = mutate_genome_ex(&m1, &mut st.rng, 1.0, multispeed, opts);
                    st.cur_loss = f32::INFINITY;
                }
                st.cur_f1_loss = None;
                st.best_f1_cand = None;
                st.reanchor_count += 1;
            }
        }

        step_i += step_advance;
    }
    clear_worker_detail();

    let mut verify_final: Vec<SidGenome> = states
        .iter()
        .map(|st| st.restart_best_genome)
        .collect();
    for st in &states {
        if let Some((_, f1_g)) = st.best_f1_cand {
            verify_final.push(f1_g);
        }
    }
    if collect_top_k {
        for st in &states {
            for &(_, tg) in &st.top_local {
                verify_final.push(tg);
            }
        }
    }
    if !verify_final.is_empty() {
        let _ = eval_population_cached_ex(
            &verify_final,
            eval_cache,
            None,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decimation,
            use_par,
            false,
        );
    }

    states
        .into_iter()
        .map(|mut st| {
            let mut best_l = eval_cache
                .get(&genome_cache_key(&st.restart_best_genome, voices_mode, multispeed))
                .copied()
                .unwrap_or(st.restart_best_loss);
            if let Some((_, f1_g)) = st.best_f1_cand.take() {
                if let Some(&v) = eval_cache.get(&genome_cache_key(&f1_g, voices_mode, multispeed)) {
                    if v < best_l {
                        best_l = v;
                        st.restart_best_genome = f1_g;
                    }
                    if collect_top_k {
                        record_top_candidate(&mut st.top_local, v, f1_g, 6, voices_mode, multispeed);
                    }
                }
            }
            if collect_top_k {
                for (tl, tg) in st.top_local.iter_mut() {
                    if let Some(&v) = eval_cache.get(&genome_cache_key(tg, voices_mode, multispeed)) {
                        *tl = v;
                    }
                }
            }
            (best_l, st.restart_best_genome, st.top_local)
        })
        .collect()
}

#[derive(Clone, Copy)]
pub struct InstrumentSaConfig {
    pub iterations: usize,
    pub task_seed: u64,
    pub voices_mode: i32,
    pub multispeed: i32,
    pub brightness: f32,
}

pub fn optimize_instrument_sa(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    seed_genome: &SidGenome,
    section_filter: Option<&FilterSpec>,
    cfg: InstrumentSaConfig,
    renderer: &FastGt2SidRenderer,
) -> (f32, f32, SidGenome) {
    optimize_instrument_sa_ex(
        samples,
        ref_feats,
        seed_genome,
        section_filter,
        cfg.iterations,
        cfg.task_seed,
        cfg.voices_mode,
        cfg.multispeed,
        cfg.brightness,
        renderer,
        &SearchOptions::default(),
    )
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_instrument_sa_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    seed_genome: &SidGenome,
    section_filter: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, f32, SidGenome) {
    let (init_l, best_l, best_g, _) = optimize_instrument_sa_top_k(
        samples,
        ref_feats,
        seed_genome,
        section_filter,
        iterations,
        task_seed,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        opts,
        1,
    );
    (init_l, best_l, best_g)
}

pub(super) fn cmp_genome_tiebreak(a: &SidGenome, b: &SidGenome) -> std::cmp::Ordering {
    a.ad.cmp(&b.ad)
        .then_with(|| a.sr.cmp(&b.sr))
        .then_with(|| a.gatetimer.cmp(&b.gatetimer))
        .then_with(|| a.firstwave.cmp(&b.firstwave))
        .then_with(|| a.role_ch.cmp(&b.role_ch))
        .then_with(|| a.has_vib.cmp(&b.has_vib))
        .then_with(|| a.vibdelay.cmp(&b.vibdelay))
        .then_with(|| a.vib_cmp.cmp(&b.vib_cmp))
        .then_with(|| a.vib_shift.cmp(&b.vib_shift))
        .then_with(|| a.wt_len.cmp(&b.wt_len))
        .then_with(|| a.wt_loop.cmp(&b.wt_loop))
        .then_with(|| a.wt_wave.cmp(&b.wt_wave))
        .then_with(|| a.wt_note.cmp(&b.wt_note))
        .then_with(|| a.pt_init.cmp(&b.pt_init))
        .then_with(|| a.pt_att_ticks.cmp(&b.pt_att_ticks))
        .then_with(|| a.pt_att_delta.cmp(&b.pt_att_delta))
        .then_with(|| a.pt_lfo_ticks.cmp(&b.pt_lfo_ticks))
        .then_with(|| a.pt_lfo_speed.cmp(&b.pt_lfo_speed))
        .then_with(|| a.pt_len.cmp(&b.pt_len))
        .then_with(|| a.pt_loop.cmp(&b.pt_loop))
        .then_with(|| a.pt_l.cmp(&b.pt_l))
        .then_with(|| a.pt_r.cmp(&b.pt_r))
        .then_with(|| a.ring_mod_ratio.total_cmp(&b.ring_mod_ratio))
        .then_with(|| a.mod_ratio_end.total_cmp(&b.mod_ratio_end))
        .then_with(|| a.mod_sweep_ticks.cmp(&b.mod_sweep_ticks))
        .then_with(|| a.max_gate_sec.total_cmp(&b.max_gate_sec))
        .then_with(|| a.dur_rows.cmp(&b.dur_rows))
}

pub(crate) struct SaSearchOutput {
    pub init_loss: f32,
    pub best_loss: f32,
    pub best_genome: SidGenome,
    pub top_k: Vec<SidGenome>,
    pub compact2: Option<(f32, SidGenome)>,
    pub compact4: Option<(f32, SidGenome)>,
}

#[inline]
pub(super) fn truncate_wt_compact(g: &SidGenome, max_rows: usize, multispeed: i32) -> SidGenome {
    let cur_len = (g.wt_len as usize).clamp(1, 16);
    if cur_len <= max_rows || max_rows == 0 {
        return *g;
    }
    let mut out = *g;
    let mut rows: Vec<(u8, u8)> = Vec::with_capacity(max_rows);
    if max_rows == 1 {
        rows.push((g.wt_wave[cur_len - 1], g.wt_note[cur_len - 1]));
    } else if max_rows == 2 {
        rows.push((g.wt_wave[0], g.wt_note[0]));
        rows.push((g.wt_wave[cur_len - 1], g.wt_note[cur_len - 1]));
    } else {
        for i in 0..(max_rows - 1) {
            rows.push((g.wt_wave[i], g.wt_note[i]));
        }
        rows.push((g.wt_wave[cur_len - 1], g.wt_note[cur_len - 1]));
    }
    let loop_idx = if g.wt_loop >= 0 && (g.wt_loop as usize) < max_rows {
        g.wt_loop
    } else {
        -1
    };
    set_wt_rows_with_loop(&mut out, &rows, loop_idx);
    sanitize_pulsetable(&mut out);
    enforce_nohr_noise_invariant(&mut out, multispeed.max(0));
    crate::sid_model::enforce_explicit_waveform_invariant(&mut out, 0x41);
    clamp_cmd_setsr_invariant(&mut out);
    out
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_instrument_sa_top_k(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    seed_genome: &SidGenome,
    section_filter: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    top_k: usize,
) -> (f32, f32, SidGenome, Vec<SidGenome>) {
    let out = optimize_instrument_sa_multi_seed_ex(
        samples,
        ref_feats,
        std::slice::from_ref(seed_genome),
        section_filter,
        iterations,
        task_seed,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        opts,
        top_k,
        false,
    );
    (out.init_loss, out.best_loss, out.best_genome, out.top_k)
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn optimize_instrument_sa_multi_seed_ex(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    seed_genomes: &[SidGenome],
    section_filter: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    top_k: usize,
    compute_compact: bool,
) -> SaSearchOutput {
    let fallback_seed = [SidGenome::default()];
    let seeds_slice = if seed_genomes.is_empty() {
        &fallback_seed[..]
    } else {
        seed_genomes
    };
    let aa_decimation = opts.enable_aa_decimation != 0;
    // In Master/Exhaustive (iterations >= 2000), F2 full-pitch steps use AA decimation directly
    // so SA scores match final quality evaluation; fast F1 screening stays AA-free.
    let search_aa_decimation = aa_decimation && iterations >= 2000;
    let use_fine_rescore = !samples.is_empty() && (iterations >= 200 || ref_feats.iter().any(|rf| rf.fine_am_ring > 0.06));
    let collect_top_k = top_k > 1 || use_fine_rescore || compute_compact;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let mut rng = SmallRng::seed_from_u64(task_seed);
    let mut eval_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();

    let (best_input_seed, init_loss) = eval_population_cached(
        seeds_slice,
        &mut eval_cache,
        None,
        samples,
        ref_feats,
        section_filter,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        search_aa_decimation,
        use_par,
    );
    let seed_genome = &best_input_seed;

    let mut global_best_genome = *seed_genome;
    let mut global_best_loss = init_loss;
    report_subprogress(
        SUBSTAGE_COARSE_SWEEP,
        0,
        (opts.restarts).max(1),
        (opts.restarts).max(1),
        global_best_loss,
    );

    let mut sweep_candidates = if opts.skip_coarse_sweep != 0 {
        let mut cands = Vec::with_capacity(seeds_slice.len().max(1));
        let mut seen = HashSet::with_capacity(seeds_slice.len().max(1));
        cands.push(*seed_genome);
        seen.insert(genome_cache_key(seed_genome, voices_mode, multispeed));
        for &g in seeds_slice {
            if seen.insert(genome_cache_key(&g, voices_mode, multispeed)) {
                cands.push(g);
            }
        }
        cands
    } else {
        generate_coarse_sweep_candidates_ex(seed_genome, multispeed, opts)
    };
    if seeds_slice.len() > 1 {
        let mut seen_init: HashSet<GenomeCacheKey> = sweep_candidates
            .iter()
            .map(|c| genome_cache_key(c, voices_mode, multispeed))
            .collect();
        for &extra_g in seeds_slice {
            let ek = genome_cache_key(&extra_g, voices_mode, multispeed);
            if seen_init.insert(ek) {
                sweep_candidates.push(extra_g);
            }
        }
    }
    let base_sweep_len = sweep_candidates.len();
    if opts.wildcard_pct > 0 {
        let n_wild = ((opts.wildcard_pct as usize) * base_sweep_len).div_ceil(100);
        let mut seen: HashSet<GenomeCacheKey> = sweep_candidates
            .iter()
            .map(|c| genome_cache_key(c, voices_mode, multispeed))
            .collect();
        let mut wild_rng = SmallRng::seed_from_u64(task_seed ^ 0x9E37_79B9_7F4A_7C15);
        let max_attempts = n_wild.saturating_mul(4).max(n_wild);
        let mut added = 0usize;
        for _ in 0..max_attempts {
            if added >= n_wild {
                break;
            }
            let wg = generate_random_genome(&mut wild_rng, seed_genome, multispeed, opts);
            let wk = genome_cache_key(&wg, voices_mode, multispeed);
            if seen.insert(wk) {
                sweep_candidates.push(wg);
                added += 1;
            }
        }
    }
    if opts.enable_analytical_seeds != 0 {
        let analytical = generate_analytical_seeds_ex(
            seed_genome,
            samples,
            ref_feats,
            renderer.sr,
            renderer.is_6581,
            multispeed,
        );
        let mut seen: HashSet<GenomeCacheKey> = sweep_candidates
            .iter()
            .map(|c| genome_cache_key(c, voices_mode, multispeed))
            .collect();
        for ag in analytical {
            let ak = genome_cache_key(&ag, voices_mode, multispeed);
            if seen.insert(ak) {
                sweep_candidates.push(ag);
            }
        }
    }

    let ref_has_vib = ref_feats.iter().any(|rf| rf.sust_vib_cents >= 4.0);
    let use_1pitch_screen = samples.len() >= 3 && compute_pitch_divergence(ref_feats) < 0.045;
    let mid_idx = samples.len() / 2;
    if opts.use_neural_seeds != 0 && !ref_feats.is_empty() {
        let nn_seeds = crate::nn_seed::predict_seeds_for_features(
            &ref_feats[mid_idx],
            samples[mid_idx].midi_pitch,
            section_filter.is_some(),
            multispeed.clamp(0, 255) as u8,
        );
        if !nn_seeds.is_empty() {
            let mut seen: HashSet<GenomeCacheKey> = sweep_candidates
                .iter()
                .map(|c| genome_cache_key(c, voices_mode, multispeed))
                .collect();
            for ng in nn_seeds {
                let nk = genome_cache_key(&ng, voices_mode, multispeed);
                if seen.insert(nk) {
                    sweep_candidates.push(ng);
                }
            }
        }
    }
    let (screen_samples, screen_ref_feats): (&[NoteSample], &[AudioFeatures]) = if use_1pitch_screen {
        (&samples[mid_idx..mid_idx + 1], &ref_feats[mid_idx..mid_idx + 1])
    } else {
        (samples, ref_feats)
    };

    let req_restarts = (opts.restarts as usize).max(1);
    let mut fast_sweep_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
    if sweep_candidates.len() > 1 {
        let _ = eval_population_cached_ex(
            &sweep_candidates[1..],
            &mut fast_sweep_cache,
            None,
            screen_samples,
            screen_ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            search_aa_decimation,
            use_par,
            !ref_has_vib,
        );
    }

    let mut fast_ranked: Vec<(f32, usize, SidGenome)> =
        Vec::with_capacity(sweep_candidates.len().saturating_sub(1));
    for (idx, &sw_cand) in sweep_candidates[1..].iter().enumerate() {
        let sw_loss = fast_sweep_cache[&genome_cache_key(&sw_cand, voices_mode, multispeed)];
        fast_ranked.push((sw_loss, idx + 1, sw_cand));
    }
    fast_ranked.sort_by(|a, b| {
        a.0.partial_cmp(&b.0)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.1.cmp(&b.1))
    });
    let verify_n = req_restarts.max(top_k).max(16).min(fast_ranked.len());
    if verify_n > 0 {
        let verify_cands: Vec<SidGenome> = fast_ranked.iter().take(verify_n).map(|x| x.2).collect();
        let _ = eval_population_cached_ex(
            &verify_cands,
            &mut eval_cache,
            None,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            search_aa_decimation,
            use_par,
            false,
        );
    }

    let mut scored_seeds: Vec<(f32, usize, SidGenome)> = Vec::with_capacity(sweep_candidates.len());
    scored_seeds.push((init_loss, 0, *seed_genome));
    for (idx, &sw_cand) in sweep_candidates[1..].iter().enumerate() {
        let ck = genome_cache_key(&sw_cand, voices_mode, multispeed);
        let sw_loss = eval_cache.get(&ck).copied().unwrap_or_else(|| fast_sweep_cache[&ck]);
        scored_seeds.push((sw_loss, idx + 1, sw_cand));
        if eval_cache.contains_key(&ck) && sw_loss < global_best_loss {
            global_best_loss = sw_loss;
            global_best_genome = sw_cand;
        }
    }

    scored_seeds.sort_by(|a, b| {
        a.0.partial_cmp(&b.0)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.1.cmp(&b.1))
    });
    let n_restarts = scored_seeds.len().min(req_restarts);
    let pop = (opts.population as usize).max(1);
    let lockstep_cuda = voices_mode == 1
        && !samples.is_empty()
        && n_restarts > 1
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
            cuda.has_gpu_feature_extraction()
                && cuda_should_batch_note_jobs(
                    cuda,
                    n_restarts.saturating_mul(pop.max(8)).saturating_mul(samples.len()),
                )
        });

    let rem_budget = if opts.sweep_counts_in_budget == 0 {
        iterations.max(24)
    } else {
        iterations.saturating_sub(sweep_candidates.len()).max(24)
    };
    let polish_pct = (opts.polish_pct as usize).min(100);
    let polish_budget = (rem_budget * polish_pct / 100).max(12);
    let anneal_budget = rem_budget.saturating_sub(polish_budget).max(12);
    // For >= 8 restarts under the CUDA 3-stage Successive-Halving funnel, divide budget by
    // effective weighted active restarts (~50% of n_restarts) so finalists keep deep cooling.
    let budget_restarts = if opts.parallel_restarts != 0 && lockstep_cuda && n_restarts >= 8 {
        n_restarts.div_ceil(2).max(4)
    } else {
        n_restarts.max(1)
    };
    let steps_per_restart = (anneal_budget / budget_restarts).max(10);
    let plateau_patience = (steps_per_restart / 2).max(10);

    let p_wild = if opts.wildcard_pct > 0 {
        (opts.wildcard_pct as f64 / 100.0) * 0.25
    } else {
        0.0
    };

    let mut cand_pool: Vec<(f32, SidGenome)> = Vec::new();
    if collect_top_k {
        for &(sl, _, sg) in scored_seeds.iter().take(top_k) {
            cand_pool.push((sl, sg));
        }
    }

    if opts.parallel_restarts != 0 && lockstep_cuda {
        let starts: Vec<(f32, SidGenome, SmallRng)> = (0..n_restarts)
            .map(|r_i| {
                let (r_loss, _, r_seed) = scored_seeds[r_i];
                let r_rng = SmallRng::seed_from_u64(
                    task_seed.wrapping_add(7919u64.wrapping_mul(r_i as u64)),
                );
                (r_loss, r_seed, r_rng)
            })
            .collect();
        let lockstep_results = run_sa_restarts_lockstep_cuda(
            starts,
            seed_genome,
            steps_per_restart,
            plateau_patience,
            pop,
            p_wild,
            &mut eval_cache,
            samples,
            ref_feats,
            screen_samples,
            screen_ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            opts,
            search_aa_decimation,
            use_par,
            collect_top_k,
        );
        for (best_l, best_g, top_local) in lockstep_results {
            if collect_top_k {
                cand_pool.push((best_l, best_g));
                cand_pool.extend(top_local);
            }
            if best_l < global_best_loss {
                global_best_loss = best_l;
                global_best_genome = best_g;
            }
        }
    } else if opts.parallel_restarts != 0 {
        let base_cache = &eval_cache;
        let sa_done = std::sync::atomic::AtomicUsize::new(0);
        let sa_best_bits = std::sync::atomic::AtomicU32::new(global_best_loss.to_bits());
        report_subprogress(
            SUBSTAGE_FUNNEL_S1,
            0,
            n_restarts.min(255) as u8,
            n_restarts.min(255) as u8,
            global_best_loss,
        );
        let sa_ctx = SaRestartContext {
            seed_genome,
            steps_per_restart,
            plateau_patience,
            pop,
            p_wild,
            samples,
            ref_feats,
            fast_samples: screen_samples,
            fast_ref_feats: screen_ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            opts,
            aa_decimation: search_aa_decimation,
        };
        let run_restart = |r_i: usize| {
            let (r_loss, _, r_seed) = scored_seeds[r_i];
            let mut local_cache = base_cache.clone();
            let mut new_entries = Vec::new();
            let mut r_rng = SmallRng::seed_from_u64(
                task_seed.wrapping_add(7919u64.wrapping_mul(r_i as u64)),
            );
            let mut top_local = if collect_top_k { Some(Vec::with_capacity(6)) } else { None };
            let (best_l, best_g) = run_sa_restart(
                r_loss,
                r_seed,
                &mut r_rng,
                &mut local_cache,
                Some(&mut new_entries),
                top_local.as_mut(),
                &sa_ctx,
            );
            let done = sa_done.fetch_add(1, std::sync::atomic::Ordering::Relaxed) + 1;
            let mut cur_bits = sa_best_bits.load(std::sync::atomic::Ordering::Relaxed);
            while best_l < f32::from_bits(cur_bits) {
                match sa_best_bits.compare_exchange_weak(
                    cur_bits,
                    best_l.to_bits(),
                    std::sync::atomic::Ordering::Relaxed,
                    std::sync::atomic::Ordering::Relaxed,
                ) {
                    Ok(_) => break,
                    Err(actual) => cur_bits = actual,
                }
            }
            let best_so_far = f32::from_bits(sa_best_bits.load(std::sync::atomic::Ordering::Relaxed));
            let pct = ((done * 100) / n_restarts.max(1)).min(99) as u8;
            report_subprogress(
                SUBSTAGE_FUNNEL_S1,
                pct,
                n_restarts.min(255) as u8,
                n_restarts.min(255) as u8,
                best_so_far,
            );
            (best_l, r_i, best_g, new_entries, top_local.unwrap_or_default())
        };
        type ParallelRestartResult = (f32, usize, SidGenome, Vec<(GenomeCacheKey, f32)>, Vec<(f32, SidGenome)>);
        let first_batch_end = n_restarts.min(2);
        let first_results: Vec<ParallelRestartResult> =
            if use_par {
                (0..first_batch_end).into_par_iter().map(run_restart).collect()
            } else {
                (0..first_batch_end).map(run_restart).collect()
            };

        let mut first_losses: Vec<f32> = Vec::with_capacity(2);
        let mut pending_entries: Vec<(GenomeCacheKey, f32)> = Vec::new();
        for (best_l, _r_i, best_g, new_entries, top_local) in first_results {
            first_losses.push(best_l);
            pending_entries.extend(new_entries);
            if collect_top_k {
                cand_pool.push((best_l, best_g));
                cand_pool.extend(top_local);
            }
            if best_l < global_best_loss {
                global_best_loss = best_l;
                global_best_genome = best_g;
            }
        }

        let skip_remaining = first_losses.len() >= 2
            && ((first_losses[0] - first_losses[1]).abs() < 0.005
                || global_best_loss < 0.03
                || (opts.target_loss > 0.0 && global_best_loss.is_finite() && global_best_loss <= opts.target_loss));

        if !skip_remaining && n_restarts > first_batch_end {
            let restart_results: Vec<ParallelRestartResult> =
                if use_par {
                    (first_batch_end..n_restarts).into_par_iter().map(run_restart).collect()
                } else {
                    (first_batch_end..n_restarts).map(run_restart).collect()
                };

            // Merge deterministically by (loss, restart index)
            for (best_l, _r_i, best_g, new_entries, top_local) in restart_results {
                pending_entries.extend(new_entries);
                if collect_top_k {
                    cand_pool.push((best_l, best_g));
                    cand_pool.extend(top_local);
                }
                if best_l < global_best_loss {
                    global_best_loss = best_l;
                    global_best_genome = best_g;
                }
            }
        }
        for (ck, v) in pending_entries {
            eval_cache.insert(ck, v);
        }
    } else {
        report_subprogress(
            SUBSTAGE_FUNNEL_S1,
            0,
            n_restarts.min(255) as u8,
            n_restarts.min(255) as u8,
            global_best_loss,
        );
        let sa_ctx = SaRestartContext {
            seed_genome,
            steps_per_restart,
            plateau_patience,
            pop,
            p_wild,
            samples,
            ref_feats,
            fast_samples: screen_samples,
            fast_ref_feats: screen_ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            opts,
            aa_decimation: search_aa_decimation,
        };
        let mut restart_losses: Vec<f32> = Vec::with_capacity(n_restarts);
        for (r_i, &(r_loss, _, r_seed)) in scored_seeds.iter().take(n_restarts).enumerate() {
            let mut top_local = if collect_top_k { Some(Vec::with_capacity(6)) } else { None };
            let (best_l, best_g) = run_sa_restart(
                r_loss,
                r_seed,
                &mut rng,
                &mut eval_cache,
                None,
                top_local.as_mut(),
                &sa_ctx,
            );
            restart_losses.push(best_l);
            if collect_top_k {
                cand_pool.push((best_l, best_g));
                if let Some(tl) = top_local {
                    cand_pool.extend(tl);
                }
            }
            if best_l < global_best_loss {
                global_best_loss = best_l;
                global_best_genome = best_g;
            }
            let pct = (((r_i + 1) * 100) / n_restarts.max(1)).min(99) as u8;
            report_subprogress(
                SUBSTAGE_FUNNEL_S1,
                pct,
                n_restarts.min(255) as u8,
                n_restarts.min(255) as u8,
                global_best_loss,
            );
            if opts.target_loss > 0.0 && global_best_loss.is_finite() && global_best_loss <= opts.target_loss {
                break;
            }
            if restart_losses.len() >= 2
                && ((restart_losses[0] - restart_losses[1]).abs() < 0.005 || global_best_loss < 0.03)
            {
                break;
            }
        }
    }

    let mut polish_rng = if opts.parallel_restarts != 0 {
        SmallRng::seed_from_u64(task_seed ^ 0xD1B5_4A32_D192_ED03)
    } else {
        rng
    };

    let use_cuda_polish = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());
    let (eff_polish_pop, polish_step_adv) = if use_cuda_polish {
        let ep = (384 / samples.len().max(1)).clamp(pop.max(16), 96);
        let adv = (ep / pop.max(1)).clamp(1, 7);
        (ep, adv)
    } else {
        (pop, 1usize)
    };

    let mut no_improve_polish = 0usize;
    let mut polish_step = 0usize;
    while polish_step < polish_budget {
        let pol_pct = ((polish_step * 100) / polish_budget.max(1)).min(99) as u8;
        report_subprogress(SUBSTAGE_LOCAL_POLISH, pol_pct, 1, 1, global_best_loss);
        let (cand_genome, loss) = if eff_polish_pop <= 1 {
            let cand = mutate_genome_ex(&global_best_genome, &mut polish_rng, 0.20, multispeed, opts);
            let ck = genome_cache_key(&cand, voices_mode, multispeed);
            let l = if let Some(&v) = eval_cache.get(&ck) {
                v
            } else {
                let v = eval_single_genome_ms_ex(
                    &cand,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    search_aa_decimation,
                    false,
                );
                eval_cache.insert(ck, v);
                v
            };
            (cand, l)
        } else {
            let mut pop_cands = Vec::with_capacity(eff_polish_pop);
            for _ in 0..eff_polish_pop {
                pop_cands.push(mutate_genome_ex(
                    &global_best_genome,
                    &mut polish_rng,
                    0.20,
                    multispeed,
                    opts,
                ));
            }
            eval_population_cached(
                &pop_cands,
                &mut eval_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                search_aa_decimation,
                use_par,
            )
        };
        if collect_top_k {
            cand_pool.push((loss, cand_genome));
        }
        if loss < global_best_loss {
            global_best_loss = loss;
            global_best_genome = cand_genome;
            no_improve_polish = 0;
        } else {
            no_improve_polish += polish_step_adv;
        }
        if no_improve_polish >= 14 {
            break;
        }
        polish_step += polish_step_adv;
    }

    let coord_aa_decimation = if opts.enable_48k_polish != 0 {
        false
    } else {
        aa_decimation
    };
    if opts.enable_coord_polish != 0 {
        if coord_aa_decimation != search_aa_decimation {
            eval_cache.clear();
            global_best_loss = eval_single_genome_ms_ex(
                &global_best_genome,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                coord_aa_decimation,
                false,
            );
            eval_cache.insert(
                genome_cache_key(&global_best_genome, voices_mode, multispeed),
                global_best_loss,
            );
        }
        let (coord_l, coord_g) = coordinate_descent_polish(
            global_best_genome,
            global_best_loss,
            &mut eval_cache,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            opts,
            coord_aa_decimation,
        );
        if coord_l < global_best_loss {
            global_best_loss = coord_l;
            global_best_genome = coord_g;
        }
    }

    // Adaptive extra-restarts for hard tonal instruments (best_loss > 0.40, restarts >= 2):
    // launch 3 deterministic rescue restarts with wider ADSR/wave/PW/vibrato exploration.
    if global_best_loss > 0.40 && opts.restarts >= 2 {
        if coord_aa_decimation != search_aa_decimation {
            eval_cache.clear();
        }
        let rescue_count = 3usize;
        let rescue_steps = steps_per_restart.max(80);
        let rescue_patience = (rescue_steps / 2).max(16);
        let rescue_p_wild = (p_wild * 2.5).clamp(0.20, 0.60);
        let lockstep_rescue_cuda = voices_mode == 1
            && !samples.is_empty()
            && crate::cuda_backend::cuda_microbatch_enabled()
            && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
                cuda.has_gpu_feature_extraction()
                    && cuda_should_batch_note_jobs(
                        cuda,
                        rescue_count.saturating_mul(pop.max(8)).saturating_mul(samples.len()),
                    )
            });

        let mut rescue_improved = false;
        if lockstep_rescue_cuda {
            let mut rescue_rngs = Vec::with_capacity(rescue_count);
            let mut rescue_inits = Vec::with_capacity(rescue_count);
            for r_k in 0..rescue_count {
                let r_seed_u64 = task_seed
                    ^ 0xA5A5_5A5A_1364_0001u64
                        .wrapping_add((r_k as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15));
                let mut r_rng = SmallRng::seed_from_u64(r_seed_u64);
                let rescue_init = match r_k {
                    0 => mutate_genome_ex(&global_best_genome, &mut r_rng, 0.65, multispeed, opts),
                    1 => {
                        let idx = (n_restarts + 1).min(scored_seeds.len().saturating_sub(1));
                        mutate_genome_ex(&scored_seeds[idx].2, &mut r_rng, 0.55, multispeed, opts)
                    }
                    _ => generate_random_genome(&mut r_rng, seed_genome, multispeed, opts),
                };
                rescue_rngs.push(r_rng);
                rescue_inits.push(rescue_init);
            }
            let _ = eval_population_cached(
                &rescue_inits,
                &mut eval_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                search_aa_decimation,
                use_par,
            );
            let starts: Vec<(f32, SidGenome, SmallRng)> = rescue_inits
                .into_iter()
                .zip(rescue_rngs)
                .map(|(init_g, r_rng)| {
                    let init_l = eval_cache[&genome_cache_key(&init_g, voices_mode, multispeed)];
                    (init_l, init_g, r_rng)
                })
                .collect();
            let rescue_results = run_sa_restarts_lockstep_cuda(
                starts,
                seed_genome,
                rescue_steps,
                rescue_patience,
                pop,
                rescue_p_wild,
                &mut eval_cache,
                samples,
                ref_feats,
                screen_samples,
                screen_ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                opts,
                search_aa_decimation,
                use_par,
                collect_top_k,
            );
            for (rl, rg, top_local) in rescue_results {
                if collect_top_k {
                    cand_pool.push((rl, rg));
                    cand_pool.extend(top_local);
                }
                if rl < global_best_loss {
                    global_best_loss = rl;
                    global_best_genome = rg;
                    rescue_improved = true;
                }
            }
        } else {
        let base_cache = &eval_cache;
        let rescue_ctx = SaRestartContext {
            seed_genome,
            steps_per_restart: rescue_steps,
            plateau_patience: rescue_patience,
            pop,
            p_wild: rescue_p_wild,
            samples,
            ref_feats,
            fast_samples: screen_samples,
            fast_ref_feats: screen_ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            opts,
            aa_decimation: search_aa_decimation,
        };
        let run_rescue = |r_k: usize| {
            let r_seed_u64 = task_seed
                ^ 0xA5A5_5A5A_1364_0001u64.wrapping_add((r_k as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15));
            let mut r_rng = SmallRng::seed_from_u64(r_seed_u64);
            let rescue_init = match r_k {
                0 => mutate_genome_ex(&global_best_genome, &mut r_rng, 0.65, multispeed, opts),
                1 => {
                    let idx = (n_restarts + 1).min(scored_seeds.len().saturating_sub(1));
                    mutate_genome_ex(&scored_seeds[idx].2, &mut r_rng, 0.55, multispeed, opts)
                }
                _ => generate_random_genome(&mut r_rng, seed_genome, multispeed, opts),
            };
            let mut local_cache = base_cache.clone();
            let r_init_loss = eval_single_genome_ms_ex(
                &rescue_init,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                search_aa_decimation,
                false,
            );
            local_cache.insert(
                genome_cache_key(&rescue_init, voices_mode, multispeed),
                r_init_loss,
            );
            let mut new_entries = Vec::new();
            let mut top_local = if collect_top_k {
                Some(Vec::with_capacity(6))
            } else {
                None
            };
            let (rl, rg) = run_sa_restart(
                r_init_loss,
                rescue_init,
                &mut r_rng,
                &mut local_cache,
                Some(&mut new_entries),
                top_local.as_mut(),
                &rescue_ctx,
            );
            (rl, r_k, rg, new_entries, top_local.unwrap_or_default())
        };
        let rescue_results: Vec<_> = if use_par {
            (0..rescue_count).into_par_iter().map(run_rescue).collect()
        } else {
            (0..rescue_count).map(run_rescue).collect()
        };
        for (rl, _rk, rg, new_entries, top_local) in rescue_results {
            for (ck, v) in new_entries {
                eval_cache.insert(ck, v);
            }
            if collect_top_k {
                cand_pool.push((rl, rg));
                cand_pool.extend(top_local);
            }
            if rl < global_best_loss {
                global_best_loss = rl;
                global_best_genome = rg;
                rescue_improved = true;
            }
        }
        }
        if rescue_improved && opts.enable_coord_polish != 0 {
            if coord_aa_decimation != search_aa_decimation {
                eval_cache.clear();
                global_best_loss = eval_single_genome_ms_ex(
                    &global_best_genome,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    coord_aa_decimation,
                    false,
                );
                eval_cache.insert(
                    genome_cache_key(&global_best_genome, voices_mode, multispeed),
                    global_best_loss,
                );
            }
            let (coord_l, coord_g) = coordinate_descent_polish(
                global_best_genome,
                global_best_loss,
                &mut eval_cache,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                opts,
                coord_aa_decimation,
            );
            if coord_l < global_best_loss {
                global_best_loss = coord_l;
                global_best_genome = coord_g;
            }
        }
    }

    type CompactPairResult = (Option<(f32, SidGenome)>, Option<(f32, SidGenome)>);
    let finalize_compact = |best_l: f32,
                            best_g: SidGenome,
                            pool: &[(f32, SidGenome)],
                            seeds: &[(f32, usize, SidGenome)],
                            cache: &mut HashMap<GenomeCacheKey, f32>|
     -> CompactPairResult {
        if !compute_compact {
            return (None, None);
        }
        let mut c2_raw: Option<SidGenome> = None;
        let mut c2_loss = f32::INFINITY;
        let mut c4_raw: Option<SidGenome> = None;
        let mut c4_loss = f32::INFINITY;

        let mut consider = |g: SidGenome, approx_l: f32| {
            let wl = g.wt_len as usize;
            let exact_l = cache
                .get(&genome_cache_key(&g, voices_mode, multispeed))
                .copied()
                .unwrap_or(approx_l);
            if wl <= 2 && exact_l < c2_loss {
                c2_loss = exact_l;
                c2_raw = Some(g);
            }
            if wl <= 4 && exact_l < c4_loss {
                c4_loss = exact_l;
                c4_raw = Some(g);
            }
        };

        consider(best_g, best_l);
        for &(pl, pg) in pool {
            consider(pg, pl);
        }
        for &(sl, _, sg) in seeds {
            if cache.contains_key(&genome_cache_key(&sg, voices_mode, multispeed)) {
                consider(sg, sl);
            }
        }
        let trunc2 = truncate_wt_compact(&best_g, 2, multispeed);
        let trunc4 = truncate_wt_compact(&best_g, 4, multispeed);
        let mut extra_verify = Vec::with_capacity(4);
        if let Some(g2) = c2_raw {
            extra_verify.push(g2);
        }
        if let Some(g4) = c4_raw {
            extra_verify.push(g4);
        }
        extra_verify.push(trunc2);
        extra_verify.push(trunc4);
        let mut local_aa_cache: Option<HashMap<GenomeCacheKey, f32>> =
            if coord_aa_decimation != search_aa_decimation {
                Some(HashMap::new())
            } else {
                None
            };
        {
            let verify_cache = local_aa_cache.as_mut().unwrap_or(cache);
            let _ = eval_population_cached(
                &extra_verify,
                verify_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                coord_aa_decimation,
                use_par,
            );
            if coord_aa_decimation != search_aa_decimation {
                c2_loss = f32::INFINITY;
                c4_loss = f32::INFINITY;
            }
            for tg in extra_verify {
                let l = verify_cache[&genome_cache_key(&tg, voices_mode, multispeed)];
                if (tg.wt_len as usize) <= 2 && l < c2_loss {
                    c2_loss = l;
                    c2_raw = Some(tg);
                }
                if (tg.wt_len as usize) <= 4 && l < c4_loss {
                    c4_loss = l;
                    c4_raw = Some(tg);
                }
            }
        }
        let mut out_c2 = c2_raw.map(|g| {
            if opts.enable_coord_polish != 0 && g != best_g {
                let (init_c2_l, pol_cache) = if let Some(ref mut aa_c) = local_aa_cache {
                    let ck = genome_cache_key(&g, voices_mode, multispeed);
                    let l = *aa_c.entry(ck).or_insert_with(|| {
                        eval_single_genome_ms_ex(
                            &g,
                            samples,
                            ref_feats,
                            section_filter,
                            voices_mode,
                            multispeed,
                            brightness,
                            renderer,
                            coord_aa_decimation,
                            false,
                        )
                    });
                    (l, aa_c)
                } else {
                    (c2_loss, &mut *cache)
                };
                coordinate_descent_polish(
                    g,
                    init_c2_l,
                    pol_cache,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    opts,
                    coord_aa_decimation,
                )
            } else {
                (c2_loss, g)
            }
        });
        let mut out_c4 = c4_raw.map(|g| {
            if opts.enable_coord_polish != 0 && g != best_g {
                let (init_c4_l, pol_cache) = if let Some(ref mut aa_c) = local_aa_cache {
                    let ck = genome_cache_key(&g, voices_mode, multispeed);
                    let l = *aa_c.entry(ck).or_insert_with(|| {
                        eval_single_genome_ms_ex(
                            &g,
                            samples,
                            ref_feats,
                            section_filter,
                            voices_mode,
                            multispeed,
                            brightness,
                            renderer,
                            coord_aa_decimation,
                            false,
                        )
                    });
                    (l, aa_c)
                } else {
                    (c4_loss, &mut *cache)
                };
                coordinate_descent_polish(
                    g,
                    init_c4_l,
                    pol_cache,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    opts,
                    coord_aa_decimation,
                )
            } else {
                (c4_loss, g)
            }
        });
        if let Some((l2, g2)) = out_c2 {
            if out_c4.is_none_or(|(l4, _)| l2 <= l4) {
                out_c4 = Some((l2, g2));
            }
        }
        if (best_g.wt_len as usize) <= 2 && out_c2.is_none_or(|(l2, _)| best_l <= l2) {
            out_c2 = Some((best_l, best_g));
        }
        if (best_g.wt_len as usize) <= 4 && out_c4.is_none_or(|(l4, _)| best_l <= l4) {
            out_c4 = Some((best_l, best_g));
        }
        (out_c2, out_c4)
    };

    if !collect_top_k {
        return SaSearchOutput {
            init_loss,
            best_loss: global_best_loss,
            best_genome: global_best_genome,
            top_k: Vec::new(),
            compact2: None,
            compact4: None,
        };
    }

    cand_pool.push((global_best_loss, global_best_genome));
    cand_pool.sort_by(|a, b| {
        a.0.total_cmp(&b.0)
            .then_with(|| cmp_genome_tiebreak(&a.1, &b.1))
    });

    if use_fine_rescore {
        // Coarse-to-Fine Stage 2: rescore top 8 distinct candidates with 1.45 ms fine AM ringing check
        let mut fine_cands: Vec<(f32, SidGenome)> = Vec::with_capacity(8);
        let mut seen_fine: HashSet<GenomeCacheKey> = HashSet::new();
        for (base_l, g) in cand_pool.iter().copied() {
            if fine_cands.len() >= 8 {
                break;
            }
            if seen_fine.insert(genome_cache_key(&g, voices_mode, multispeed)) {
                fine_cands.push((base_l, g));
            }
        }
        let n_s = samples.len();
        let total_fine_jobs = fine_cands.len().saturating_mul(n_s);
        let fine_dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
        let fine_ms = ms_u8(multispeed);
        let use_gpu_fine = voices_mode == 1
            && n_s > 0
            && crate::cuda_backend::global_cuda_engine()
                .is_some_and(|cuda| cuda.has_gpu_feature_extraction());
        let (gpu_fine_losses, gpu_fine_feats): (Option<Vec<f32>>, Option<Vec<AudioFeatures>>) =
            if use_gpu_fine {
                let mut jobs_with_idx = Vec::with_capacity(total_fine_jobs);
                let mut job_pitches = Vec::with_capacity(total_fine_jobs);
                let mut job_gates = Vec::with_capacity(total_fine_jobs);
                let mut job_flags = Vec::with_capacity(total_fine_jobs);
                let mut fine_genomes = Vec::with_capacity(fine_cands.len());
                let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                for (g_idx, (_, g)) in fine_cands.iter().enumerate() {
                    fine_genomes.push(*g);
                    for (s_idx, s) in samples.iter().enumerate() {
                        let vf = renderer.build_voice_frames_ex(
                            g,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            0.0,
                        );
                        jobs_with_idx.push((
                            g_idx * n_s + s_idx,
                            build_gpu_note_job_with_filter(&vf, g, section_filter, renderer, true, s.midi_pitch),
                        ));
                        job_pitches.push(s.midi_pitch);
                        job_gates.push(Some(s.gate_sec as f64));
                        job_flags.push(candidate_patch_flags(g, section_filter, &ref_feats[s_idx], false));
                    }
                }
                if let Some(losses) = try_upload_ref_handle(ref_feats).and_then(|ref_h| {
                    try_eval_note_losses_cuda(
                        &jobs_with_idx,
                        &ref_h,
                        &fine_genomes,
                        &job_pitches,
                        &job_gates,
                        &fine_dyns,
                        Some(&job_flags),
                        renderer,
                        aa_decimation,
                        brightness,
                        fine_ms,
                        true,
                        false,
                    )
                }) {
                    (Some(losses), None)
                } else {
                    (
                        None,
                        try_render_note_features_cuda_with_flags(
                            &jobs_with_idx,
                            &job_pitches,
                            &job_gates,
                            Some(&job_flags),
                            renderer,
                            aa_decimation,
                        ),
                    )
                }
            } else {
                (None, None)
            };

        let mut fine_pool: Vec<(f32, SidGenome)> = if let Some(losses) = gpu_fine_losses {
            fine_cands
                .iter()
                .zip(losses)
                .map(|(&(_, g), total_l)| (total_l, g))
                .collect()
        } else if let Some(all_feats) = gpu_fine_feats {
            fine_cands
                .iter()
                .enumerate()
                .map(|(g_idx, &(base_l, g))| {
                    let base = g_idx * n_s;
                    let fine_pen =
                        crate::loss::eval_fine_am_ring_penalty(ref_feats, &all_feats[base..base + n_s]);
                    (base_l + fine_pen, g)
                })
                .collect()
        } else {
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            let eval_fine = |&(base_l, g): &(f32, SidGenome)| -> (f32, SidGenome) {
                let mut cand_feats = Vec::with_capacity(samples.len());
                for (i, s) in samples.iter().enumerate() {
                    let (wav_c, ep_c, raw_peak_c) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
                        &g,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        voices_mode,
                        section_filter,
                        true,
                        aa_decimation,
                        None,
                        exact_sec,
                    );
                    let flags = ref_feats
                        .get(i)
                        .map_or(0, |rf| candidate_patch_flags(&g, section_filter, rf, false));
                    cand_feats.push(compute_audio_features_with_peak(
                        &wav_c,
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        ep_c,
                        Some(raw_peak_c),
                        flags,
                    ));
                }
                let fine_pen = crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats);
                (base_l + fine_pen, g)
            };
            if use_par {
                fine_cands.par_iter().map(eval_fine).collect()
            } else {
                fine_cands.iter().map(eval_fine).collect()
            }
        };
        if !fine_pool.is_empty() {
            fine_pool.sort_by(|a, b| {
                a.0.total_cmp(&b.0)
                    .then_with(|| cmp_genome_tiebreak(&a.1, &b.1))
            });
            global_best_loss = fine_pool[0].0;
            global_best_genome = fine_pool[0].1;
            if !samples.is_empty() {
                let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                let mut cand_feats = Vec::with_capacity(samples.len());
                for (i, s) in samples.iter().enumerate() {
                    let (wav_c, ep_c, raw_peak_c) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
                        &global_best_genome,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        voices_mode,
                        section_filter,
                        true,
                        aa_decimation,
                        None,
                        exact_sec,
                    );
                    let flags = ref_feats
                        .get(i)
                        .map_or(0, |rf| candidate_patch_flags(&global_best_genome, section_filter, rf, false));
                    cand_feats.push(compute_audio_features_with_peak(
                        &wav_c,
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        ep_c,
                        Some(raw_peak_c),
                        flags,
                    ));
                }
                let dyns_canon: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
                let base_canon = compute_patch_loss_ms(
                    ref_feats,
                    &cand_feats,
                    &global_best_genome,
                    &dyns_canon,
                    brightness,
                    ms_u8(multispeed),
                );
                let fine_canon = crate::loss::eval_fine_am_ring_penalty(ref_feats, &cand_feats);
                let tot_canon = base_canon + fine_canon;
                if tot_canon.is_finite() {
                    global_best_loss = tot_canon;
                }
            }
            let (mut compact2, mut compact4) = finalize_compact(
                global_best_loss,
                global_best_genome,
                &cand_pool,
                &scored_seeds,
                &mut eval_cache,
            );
            let max_note_frames = max_rendered_note_frames(samples, ref_feats, multispeed);
            canonicalize_dead_vibrato(&mut global_best_genome, max_note_frames);
            if let Some((_, ref mut g2)) = compact2 {
                canonicalize_dead_vibrato(g2, max_note_frames);
            }
            if let Some((_, ref mut g4)) = compact4 {
                canonicalize_dead_vibrato(g4, max_note_frames);
            }
            let mut top_unique = Vec::with_capacity(top_k.max(1));
            if top_k > 1 {
                let mut seen_top: HashSet<GenomeCacheKey> = HashSet::new();
                for (_, mut g) in fine_pool {
                    if top_unique.len() >= top_k {
                        break;
                    }
                    canonicalize_dead_vibrato(&mut g, max_note_frames);
                    if seen_top.insert(genome_cache_key(&g, voices_mode, multispeed)) {
                        top_unique.push(g);
                    }
                }
                for (_, mut g) in cand_pool {
                    if top_unique.len() >= top_k {
                        break;
                    }
                    canonicalize_dead_vibrato(&mut g, max_note_frames);
                    if seen_top.insert(genome_cache_key(&g, voices_mode, multispeed)) {
                        top_unique.push(g);
                    }
                }
            }
            return SaSearchOutput {
                init_loss,
                best_loss: global_best_loss,
                best_genome: global_best_genome,
                top_k: top_unique,
                compact2,
                compact4,
            };
        }
    }

    let (mut compact2, mut compact4) = finalize_compact(
        global_best_loss,
        global_best_genome,
        &cand_pool,
        &scored_seeds,
        &mut eval_cache,
    );
    let max_note_frames = max_rendered_note_frames(samples, ref_feats, multispeed);
    canonicalize_dead_vibrato(&mut global_best_genome, max_note_frames);
    if let Some((_, ref mut g2)) = compact2 {
        canonicalize_dead_vibrato(g2, max_note_frames);
    }
    if let Some((_, ref mut g4)) = compact4 {
        canonicalize_dead_vibrato(g4, max_note_frames);
    }
    let mut top_unique = Vec::with_capacity(top_k.max(1));
    if top_k > 1 {
        let mut seen_top: HashSet<GenomeCacheKey> = HashSet::new();
        // Always include the final winner first
        if seen_top.insert(genome_cache_key(&global_best_genome, voices_mode, multispeed)) {
            top_unique.push(global_best_genome);
        }
        for (_, mut g) in cand_pool {
            if top_unique.len() >= top_k {
                break;
            }
            canonicalize_dead_vibrato(&mut g, max_note_frames);
            let k = genome_cache_key(&g, voices_mode, multispeed);
            if seen_top.insert(k) {
                top_unique.push(g);
            }
        }
    }

    // Canonicalize final returned loss on CPU so bit-identical determinism holds across CPU/GPU batch paths.
    if !samples.is_empty() {
        let canon_aa = if opts.enable_coord_polish != 0 {
            aa_decimation
        } else {
            search_aa_decimation
        };
        let canon_l = eval_single_genome_ms_ex(
            &global_best_genome,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            canon_aa,
            false,
        );
        if canon_l.is_finite() {
            global_best_loss = canon_l;
        }
    }

    SaSearchOutput {
        init_loss,
        best_loss: global_best_loss,
        best_genome: global_best_genome,
        top_k: top_unique,
        compact2,
        compact4,
    }
}

#[allow(clippy::too_many_arguments)]
fn eval_pairs_cached_ms_ex(
    pairs: &[(SidGenome, FilterSpec)],
    cache: &mut HashMap<GenomeFilterCacheKey, f32>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decimation: bool,
    use_par: bool,
    fast_f1: bool,
) {
    let mut uncached: Vec<(GenomeFilterCacheKey, SidGenome, FilterSpec)> = Vec::new();
    let mut queued: HashSet<GenomeFilterCacheKey> = HashSet::new();
    for &(g, f) in pairs {
        let nf = if f.filt_enabled != 0 {
            f
        } else {
            FilterSpec::default()
        };
        let ck = genome_filter_cache_key(&g, active_filter_opt(&nf), voices_mode, multispeed);
        if !cache.contains_key(&ck) && queued.insert(ck.clone()) {
            uncached.push((ck, g, nf));
        }
    }
    if uncached.is_empty() {
        return;
    }
    let raw_pairs: Vec<(SidGenome, FilterSpec)> =
        uncached.iter().map(|(_, g, f)| (*g, *f)).collect();
    let losses = eval_genome_filter_pairs_ms_ex(
        &raw_pairs,
        samples,
        ref_feats,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        aa_decimation,
        use_par,
        fast_f1,
    );
    for ((ck, _, _), l) in uncached.into_iter().zip(losses) {
        cache.insert(ck, l);
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn optimize_instrument_multi_seed_pairs_ex(
    seeds: &[(SidGenome, FilterSpec)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (SidGenome, FilterSpec, f32) {
    let fallback = [(SidGenome::default(), FilterSpec::default())];
    let seeds_slice = if seeds.is_empty() {
        &fallback[..]
    } else {
        seeds
    };
    let normalize_filter = |f: &FilterSpec| -> FilterSpec {
        if f.filt_enabled != 0 {
            *f
        } else {
            FilterSpec::default()
        }
    };
    let aa_decimation = opts.enable_aa_decimation != 0;
    let search_aa_decimation = false;
    let use_par = should_use_rayon(opts.max_inner_threads);

    let use_1pitch_screen = samples.len() >= 3 && compute_pitch_divergence(ref_feats) < 0.045;
    let mid_idx = samples.len() / 2;
    let (screen_samples, screen_ref_feats): (&[NoteSample], &[AudioFeatures]) = if use_1pitch_screen
    {
        (&samples[mid_idx..mid_idx + 1], &ref_feats[mid_idx..mid_idx + 1])
    } else {
        (samples, ref_feats)
    };

    let init_pairs: Vec<(SidGenome, FilterSpec)> = seeds_slice
        .iter()
        .map(|&(g, f)| (g, normalize_filter(&f)))
        .collect();
    let mut gf_cache: HashMap<GenomeFilterCacheKey, f32> = HashMap::new();
    eval_pairs_cached_ms_ex(
        &init_pairs,
        &mut gf_cache,
        samples,
        ref_feats,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        search_aa_decimation,
        use_par,
        false,
    );

    let mut global_best_genome = init_pairs[0].0;
    let mut global_best_filter = init_pairs[0].1;
    let mut global_best_loss = f32::INFINITY;
    for &(g, f) in &init_pairs {
        let l = gf_cache[&genome_filter_cache_key(&g, active_filter_opt(&f), voices_mode, multispeed)];
        if l.is_finite() && l < global_best_loss {
            global_best_loss = l;
            global_best_genome = g;
            global_best_filter = f;
        }
    }
    if !global_best_loss.is_finite() {
        global_best_loss = f32::INFINITY;
    }

    let n_r = init_pairs.len();
    report_subprogress(
        SUBSTAGE_COARSE_SWEEP,
        0,
        n_r.min(255) as u8,
        n_r.min(255) as u8,
        global_best_loss,
    );

    let pop = (opts.population as usize).max(1);
    let use_cuda_batch = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());
    let lockstep_cuda = use_cuda_batch
        && n_r > 1
        && crate::cuda_backend::global_cuda_engine().is_some_and(|cuda| {
            cuda_should_batch_note_jobs(
                cuda,
                n_r.saturating_mul(pop.max(8)).saturating_mul(samples.len()),
            )
        });

    let rem_budget = if opts.sweep_counts_in_budget == 0 {
        iterations.max(24)
    } else {
        iterations.saturating_sub(n_r).max(24)
    };
    let polish_pct = (opts.polish_pct as usize).min(100);
    let polish_budget = (rem_budget * polish_pct / 100).max(12);
    let anneal_budget = rem_budget.saturating_sub(polish_budget).max(12);
    let budget_restarts = if lockstep_cuda && n_r >= 8 {
        n_r.div_ceil(2).max(4)
    } else {
        n_r.max(1)
    };
    let steps_per_restart = (anneal_budget / budget_restarts).max(10);
    let plateau_patience = (steps_per_restart / 2).max(10);
    let p_wild = if opts.wildcard_pct > 0 {
        (opts.wildcard_pct as f64 / 100.0) * 0.25
    } else {
        0.0
    };

    struct PairRestartState {
        seed_genome: SidGenome,
        cur_genome: SidGenome,
        cur_loss: f32,
        cur_f1_loss: Option<f32>,
        best_f1_cand: Option<(f32, SidGenome)>,
        restart_best_loss: f32,
        plateau_best_loss: f32,
        sig_best_loss: f32,
        restart_best_genome: SidGenome,
        filter: FilterSpec,
        no_improve: usize,
        no_sig_improve: usize,
        last_reanchor_no_improve: usize,
        reanchor_count: usize,
        top_local: Vec<(f32, SidGenome)>,
        active: bool,
        rng: SmallRng,
    }

    let mut states: Vec<PairRestartState> = init_pairs
        .iter()
        .enumerate()
        .map(|(r_i, &(r_seed, r_filter))| {
            let r_loss = gf_cache
                [&genome_filter_cache_key(&r_seed, active_filter_opt(&r_filter), voices_mode, multispeed)];
            let rng = SmallRng::seed_from_u64(
                task_seed.wrapping_add(7919u64.wrapping_mul(r_i as u64)),
            );
            PairRestartState {
                seed_genome: r_seed,
                cur_genome: r_seed,
                cur_loss: r_loss,
                cur_f1_loss: None,
                best_f1_cand: None,
                restart_best_loss: r_loss,
                plateau_best_loss: r_loss,
                sig_best_loss: r_loss,
                restart_best_genome: r_seed,
                filter: r_filter,
                no_improve: 0,
                no_sig_improve: 0,
                last_reanchor_no_improve: 0,
                reanchor_count: 0,
                top_local: Vec::with_capacity(6),
                active: true,
                rng,
            }
        })
        .collect();

    let funnel_enabled = n_r >= 6;
    let (cp_steps, recent_improve_grace) = funnel_checkpoints(steps_per_restart);
    let mut next_cp = 0usize;

    let (_, explore_steps, sig_patience) = sa_patience_params(steps_per_restart);
    let base_pop = if use_cuda_batch { pop.max(8) } else { pop.max(1) };
    let mut fast_cache: HashMap<GenomeFilterCacheKey, f32> = HashMap::new();
    let ref_has_vib = ref_feats.iter().any(|rf| rf.sust_vib_cents >= 4.0);
    let mut step_i = 0usize;

    while step_i < steps_per_restart {
        let hit_cp = funnel_enabled && next_cp < cp_steps.len() && step_i >= cp_steps[next_cp];
        if hit_cp {
            let mut verify_bests: Vec<(SidGenome, FilterSpec)> =
                Vec::with_capacity(states.len() * 2);
            for s in states.iter().filter(|s| s.active) {
                verify_bests.push((s.restart_best_genome, s.filter));
                if let Some((_, f1_g)) = s.best_f1_cand {
                    verify_bests.push((f1_g, s.filter));
                }
            }
            if !verify_bests.is_empty() {
                eval_pairs_cached_ms_ex(
                    &verify_bests,
                    &mut gf_cache,
                    samples,
                    ref_feats,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    search_aa_decimation,
                    use_par,
                    false,
                );
                for st in states.iter_mut().filter(|s| s.active) {
                    let f_opt = active_filter_opt(&st.filter);
                    let mut best_l = gf_cache
                        [&genome_filter_cache_key(&st.restart_best_genome, f_opt, voices_mode, multispeed)];
                    let mut best_g = st.restart_best_genome;
                    if let Some((_, f1_g)) = st.best_f1_cand.take() {
                        let f1_l = gf_cache
                            [&genome_filter_cache_key(&f1_g, f_opt, voices_mode, multispeed)];
                        if f1_l.is_finite() && (!best_l.is_finite() || f1_l < best_l) {
                            best_l = f1_l;
                            best_g = f1_g;
                        }
                    }
                    if best_l.is_finite() && (!st.restart_best_loss.is_finite() || best_l < st.restart_best_loss) {
                        if best_l < st.plateau_best_loss - 1e-4 {
                            st.plateau_best_loss = best_l;
                            st.no_improve = 0;
                            st.last_reanchor_no_improve = 0;
                        }
                        if best_l < st.sig_best_loss - 0.002 {
                            st.sig_best_loss = best_l;
                            st.no_sig_improve = 0;
                        }
                        st.restart_best_loss = best_l;
                        st.restart_best_genome = best_g;
                    }
                }
            }
            let active_losses: Vec<(usize, f32, usize)> = states
                .iter()
                .enumerate()
                .filter(|(_, s)| s.active)
                .map(|(i, s)| (i, s.restart_best_loss, s.no_improve))
                .collect();
            let (donors, laggards) = select_funnel_laggards(&active_losses, recent_improve_grace);
            if next_cp < 2 {
                let donor_snapshots: Vec<(SidGenome, FilterSpec)> = donors
                    .iter()
                    .map(|&di| (states[di].restart_best_genome, states[di].filter))
                    .collect();
                let mut replaced_pairs: Vec<(usize, SidGenome, FilterSpec)> =
                    Vec::with_capacity(laggards.len());
                let pbt_temp = pbt_temp_for_step(step_i, steps_per_restart);
                for (li_pos, &idx) in laggards.iter().enumerate() {
                    if donor_snapshots.is_empty() {
                        break;
                    }
                    let (base_d, base_f) = &donor_snapshots[li_pos % donor_snapshots.len()];
                    let other_d = (donor_snapshots.len() >= 2)
                        .then(|| &donor_snapshots[(li_pos + 1) % donor_snapshots.len()].0);
                    let st = &mut states[idx];
                    let mutated =
                        pbt_breed_replacement(base_d, other_d, &mut st.rng, pbt_temp, multispeed, opts);
                    replaced_pairs.push((idx, mutated, *base_f));
                }
                if !replaced_pairs.is_empty() {
                    let pair_list: Vec<(SidGenome, FilterSpec)> =
                        replaced_pairs.iter().map(|&(_, g, f)| (g, f)).collect();
                    eval_pairs_cached_ms_ex(
                        &pair_list,
                        &mut gf_cache,
                        samples,
                        ref_feats,
                        voices_mode,
                        multispeed,
                        brightness,
                        renderer,
                        search_aa_decimation,
                        use_par,
                        false,
                    );
                    for (idx, new_g, new_f) in replaced_pairs {
                        let f_opt = active_filter_opt(&new_f);
                        let new_l = gf_cache[&genome_filter_cache_key(&new_g, f_opt, voices_mode, multispeed)];
                        let st = &mut states[idx];
                        st.cur_genome = new_g;
                        st.filter = new_f;
                        st.cur_loss = new_l;
                        st.cur_f1_loss = None;
                        st.best_f1_cand = None;
                        st.restart_best_genome = new_g;
                        st.restart_best_loss = new_l;
                        st.plateau_best_loss = new_l;
                        st.sig_best_loss = new_l;
                        st.no_improve = 0;
                        st.no_sig_improve = 0;
                        st.last_reanchor_no_improve = 0;
                        st.top_local.clear();
                        if new_l.is_finite() {
                            record_top_candidate(&mut st.top_local, new_l, new_g, 6, voices_mode, multispeed);
                        }
                    }
                }
            } else {
                for idx in laggards {
                    states[idx].active = false;
                }
            }
            next_cp += 1;
        }

        let temp = (1.0 - (step_i as f64) / (steps_per_restart.max(1) as f64)).max(0.20);
        let n_active = states.iter().filter(|s| s.active).count();
        if n_active == 0 {
            break;
        }
        let sub_stage = if !funnel_enabled || next_cp >= 2 {
            SUBSTAGE_FUNNEL_S3
        } else if next_cp >= 1 {
            SUBSTAGE_FUNNEL_S2
        } else {
            SUBSTAGE_FUNNEL_S1
        };
        let sub_pct = ((step_i * 100) / steps_per_restart.max(1)).min(99) as u8;
        let cur_best_l = states
            .iter()
            .map(|s| s.restart_best_loss)
            .fold(global_best_loss, f32::min);
        report_subprogress(
            sub_stage,
            sub_pct,
            n_active.min(255) as u8,
            n_r.min(255) as u8,
            cur_best_l,
        );
        report_worker_top_losses(
            step_i + 1,
            steps_per_restart,
            temp,
            states.iter().filter(|s| s.active).map(|s| s.restart_best_loss),
        );
        if opts.target_loss > 0.0 && cur_best_l.is_finite() && cur_best_l <= opts.target_loss {
            break;
        }

        let (cands_per_r, step_advance) = if use_cuda_batch {
            cuda_sa_batch_params(n_active, pop, samples.len(), plateau_patience)
        } else {
            (pop.max(1), 1usize)
        };
        let is_f2_step = ref_has_vib
            || step_i.is_multiple_of(6)
            || hit_cp
            || (step_i + step_advance >= steps_per_restart);

        let donor_snapshot: Vec<(usize, f32, SidGenome, u8, u8)> = states
            .iter()
            .enumerate()
            .filter(|(_, s)| s.active)
            .map(|(i, s)| (i, s.restart_best_loss, s.restart_best_genome, s.filter.filt_enabled, s.filter.filt_mode))
            .collect();

        let mut active_indices: Vec<usize> = Vec::with_capacity(n_active);
        let mut flat_cands: Vec<(SidGenome, FilterSpec)> =
            Vec::with_capacity(n_active * cands_per_r);
        let mut local_cands: Vec<SidGenome> = Vec::with_capacity(cands_per_r);
        let mut extra_eval: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(n_active * 2);

        for (r_i, st) in states.iter_mut().enumerate() {
            if !st.active {
                continue;
            }
            active_indices.push(r_i);
            // Island separation: even restarts explore independently; odd restarts use strict donor crossover.
            let better_donors: Vec<SidGenome> = if (r_i & 1) == 1 {
                donor_snapshot
                    .iter()
                    .filter(|&&(di, dl, _, df_en, df_mode)| {
                        di != r_i
                            && dl < st.restart_best_loss - 1e-4
                            && df_en == st.filter.filt_enabled
                            && (df_en == 0 || df_mode == st.filter.filt_mode)
                    })
                    .map(|&(_, _, dg, _, _)| dg)
                    .collect()
            } else {
                Vec::new()
            };
            local_cands.clear();
            for m_idx in 0..cands_per_r {
                let cand = if p_wild > 0.0 && st.rng.random::<f64>() < p_wild {
                    generate_random_genome(&mut st.rng, &st.seed_genome, multispeed, opts)
                } else if n_active >= 2
                    && !better_donors.is_empty()
                    && st.rng.random::<f64>() < 0.10
                {
                    let donor = better_donors[st.rng.random_range(0..better_donors.len())];
                    let child = crossover_genomes(&st.cur_genome, &donor, &mut st.rng, multispeed);
                    if st.rng.random_bool(0.5) {
                        mutate_genome_ex(&child, &mut st.rng, (temp * 0.65).max(0.20), multispeed, opts)
                    } else {
                        child
                    }
                } else if m_idx >= base_pop && (m_idx & 1) == 1 {
                    let parent = local_cands[m_idx % base_pop];
                    mutate_genome_ex(&parent, &mut st.rng, (temp * 0.85).max(0.20), multispeed, opts)
                } else {
                    mutate_genome_ex(&st.cur_genome, &mut st.rng, temp, multispeed, opts)
                };
                local_cands.push(cand);
                flat_cands.push((cand, st.filter));
            }
            if is_f2_step {
                if let Some((_, f1_g)) = st.best_f1_cand {
                    extra_eval.push((f1_g, st.filter));
                }
                if st.cur_f1_loss.is_some() {
                    extra_eval.push((st.cur_genome, st.filter));
                }
            } else if st.cur_f1_loss.is_none() {
                extra_eval.push((st.cur_genome, st.filter));
            }
        }

        let mut all_batch_pairs = Vec::with_capacity(flat_cands.len() + extra_eval.len());
        all_batch_pairs.extend_from_slice(&flat_cands);
        all_batch_pairs.extend_from_slice(&extra_eval);

        let step_cache: &HashMap<GenomeFilterCacheKey, f32> = if is_f2_step {
            eval_pairs_cached_ms_ex(
                &all_batch_pairs,
                &mut gf_cache,
                samples,
                ref_feats,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                search_aa_decimation,
                use_par,
                false,
            );
            &gf_cache
        } else {
            eval_pairs_cached_ms_ex(
                &all_batch_pairs,
                &mut fast_cache,
                screen_samples,
                screen_ref_feats,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                search_aa_decimation,
                use_par,
                true,
            );
            &fast_cache
        };

        for (chunk_idx, &r_i) in active_indices.iter().enumerate() {
            let base = chunk_idx * cands_per_r;
            let slice = &flat_cands[base..base + cands_per_r];
            let st = &mut states[r_i];
            let f_opt = active_filter_opt(&st.filter);
            let mut cand_genome = slice[0].0;
            let mut loss = f32::INFINITY;
            for &(cg, _) in slice {
                let l = step_cache[&genome_filter_cache_key(&cg, f_opt, voices_mode, multispeed)];
                if l.is_finite() && l < loss {
                    loss = l;
                    cand_genome = cg;
                }
            }

            if is_f2_step {
                if st.cur_f1_loss.take().is_some() {
                    let cur_l = step_cache
                        [&genome_filter_cache_key(&st.cur_genome, f_opt, voices_mode, multispeed)];
                    if cur_l.is_finite() {
                        st.cur_loss = cur_l;
                    }
                }
                if let Some((_, f1_g)) = st.best_f1_cand.take() {
                    let f1_f2_l =
                        step_cache[&genome_filter_cache_key(&f1_g, f_opt, voices_mode, multispeed)];
                    if f1_f2_l.is_finite() && f1_f2_l < loss {
                        loss = f1_f2_l;
                        cand_genome = f1_g;
                    }
                }
                if loss.is_finite() {
                    record_top_candidate(&mut st.top_local, loss, cand_genome, 6, voices_mode, multispeed);
                    if loss < st.restart_best_loss {
                        st.restart_best_loss = loss;
                        st.restart_best_genome = cand_genome;
                    }
                    if loss < st.plateau_best_loss - 1e-4 {
                        st.plateau_best_loss = loss;
                        st.no_improve = 0;
                        st.last_reanchor_no_improve = 0;
                    } else {
                        st.no_improve += step_advance;
                    }
                    if loss < st.sig_best_loss - 0.002 {
                        st.sig_best_loss = loss;
                        st.no_sig_improve = 0;
                    } else {
                        st.no_sig_improve += step_advance;
                    }

                    let accept = !st.cur_loss.is_finite()
                        || loss <= st.cur_loss
                        || st.rng.random::<f64>() < (-((loss - st.cur_loss) as f64) / (0.012 * temp)).exp();
                    if accept {
                        st.cur_genome = cand_genome;
                        st.cur_loss = loss;
                    }
                } else {
                    st.no_improve += step_advance;
                    st.no_sig_improve += step_advance;
                }
            } else if loss.is_finite() {
                let cur_f1_l = st.cur_f1_loss.unwrap_or_else(|| {
                    step_cache
                        [&genome_filter_cache_key(&st.cur_genome, f_opt, voices_mode, multispeed)]
                });
                let had_f1_best = st.best_f1_cand.is_some();
                let f1_improved = st
                    .best_f1_cand
                    .as_ref()
                    .is_none_or(|&(bl, _)| loss < bl - 1e-4);
                let f1_sig = st
                    .best_f1_cand
                    .as_ref()
                    .is_none_or(|&(bl, _)| loss < bl - 0.002);
                if st.best_f1_cand.as_ref().is_none_or(|&(bl, _)| loss < bl) {
                    st.best_f1_cand = Some((loss, cand_genome));
                }
                let accept_f1 = !cur_f1_l.is_finite()
                    || loss <= cur_f1_l
                    || st.rng.random::<f64>() < (-((loss - cur_f1_l) as f64) / (0.012 * temp)).exp();
                if accept_f1 {
                    st.cur_genome = cand_genome;
                    st.cur_f1_loss = Some(loss);
                }
                if had_f1_best {
                    if f1_improved {
                        st.no_improve = 0;
                    } else {
                        st.no_improve += step_advance;
                    }
                    if f1_sig {
                        st.no_sig_improve = 0;
                    } else {
                        st.no_sig_improve += step_advance;
                    }
                }
            } else {
                st.no_improve += step_advance;
                st.no_sig_improve += step_advance;
            }
            let reanchor_interval = (plateau_patience / 2).max(6);
            if st.no_improve >= plateau_patience
                || (step_i >= explore_steps && st.no_sig_improve >= sig_patience)
            {
                st.active = false;
            } else if st.no_improve == 0 {
                st.last_reanchor_no_improve = 0;
            } else if st.no_improve >= st.last_reanchor_no_improve + reanchor_interval {
                st.last_reanchor_no_improve = st.no_improve;
                if let Some((ra_loss, ra_genome)) = select_reanchor_branch(
                    &st.cur_genome,
                    st.restart_best_loss,
                    st.restart_best_genome,
                    &st.top_local,
                    st.reanchor_count,
                    voices_mode,
                    multispeed,
                ) {
                    st.cur_genome = ra_genome;
                    st.cur_loss = ra_loss;
                } else {
                    let m1 = mutate_genome_ex(&st.cur_genome, &mut st.rng, 1.0, multispeed, opts);
                    st.cur_genome = mutate_genome_ex(&m1, &mut st.rng, 1.0, multispeed, opts);
                    st.cur_loss = f32::INFINITY;
                }
                st.cur_f1_loss = None;
                st.best_f1_cand = None;
                st.reanchor_count += 1;
            }
        }

        step_i += step_advance;
    }

    let mut verify_final: Vec<(SidGenome, FilterSpec)> =
        Vec::with_capacity(states.len() * 2);
    for st in &states {
        verify_final.push((st.restart_best_genome, st.filter));
        if let Some((_, f1_g)) = st.best_f1_cand {
            verify_final.push((f1_g, st.filter));
        }
    }
    if !verify_final.is_empty() {
        eval_pairs_cached_ms_ex(
            &verify_final,
            &mut gf_cache,
            samples,
            ref_feats,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            search_aa_decimation,
            use_par,
            false,
        );
    }

    for mut st in states {
        let f_opt = active_filter_opt(&st.filter);
        let mut best_l = gf_cache
            .get(&genome_filter_cache_key(&st.restart_best_genome, f_opt, voices_mode, multispeed))
            .copied()
            .unwrap_or(st.restart_best_loss);
        if let Some((_, f1_g)) = st.best_f1_cand.take() {
            if let Some(&v) =
                gf_cache.get(&genome_filter_cache_key(&f1_g, f_opt, voices_mode, multispeed))
            {
                if v < best_l {
                    best_l = v;
                    st.restart_best_genome = f1_g;
                }
            }
        }
        if best_l.is_finite() && best_l < global_best_loss {
            global_best_loss = best_l;
            global_best_genome = st.restart_best_genome;
            global_best_filter = st.filter;
        }
    }

    let mut polish_rng = SmallRng::seed_from_u64(task_seed ^ 0xD1B5_4A32_D192_ED03);
    let win_f_opt = active_filter_opt(&global_best_filter);
    let (eff_polish_pop, polish_step_adv) = if use_cuda_batch {
        let ep = (384 / samples.len().max(1)).clamp(pop.max(16), 96);
        let adv = (ep / pop.max(1)).clamp(1, 7);
        (ep, adv)
    } else {
        (pop, 1usize)
    };

    let mut no_improve_polish = 0usize;
    let mut polish_step = 0usize;
    while polish_step < polish_budget {
        let pol_pct = ((polish_step * 100) / polish_budget.max(1)).min(99) as u8;
        report_subprogress(SUBSTAGE_LOCAL_POLISH, pol_pct, 1, 1, global_best_loss);
        let mut pop_cands: Vec<(SidGenome, FilterSpec)> =
            Vec::with_capacity(eff_polish_pop.max(1));
        for _ in 0..eff_polish_pop.max(1) {
            pop_cands.push((
                mutate_genome_ex(&global_best_genome, &mut polish_rng, 0.20, multispeed, opts),
                global_best_filter,
            ));
        }
        eval_pairs_cached_ms_ex(
            &pop_cands,
            &mut gf_cache,
            samples,
            ref_feats,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            search_aa_decimation,
            use_par,
            false,
        );
        let mut cand_genome = pop_cands[0].0;
        let mut loss = f32::INFINITY;
        for &(cg, _) in &pop_cands {
            let l = gf_cache[&genome_filter_cache_key(&cg, win_f_opt, voices_mode, multispeed)];
            if l.is_finite() && l < loss {
                loss = l;
                cand_genome = cg;
            }
        }
        if loss.is_finite() && loss < global_best_loss {
            global_best_loss = loss;
            global_best_genome = cand_genome;
            no_improve_polish = 0;
        } else {
            no_improve_polish += polish_step_adv;
        }
        if no_improve_polish >= 14 {
            break;
        }
        polish_step += polish_step_adv;
    }

    let coord_aa_decimation = if opts.enable_48k_polish != 0 {
        false
    } else {
        aa_decimation
    };
    if opts.enable_coord_polish != 0 {
        let mut coord_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
        if coord_aa_decimation != search_aa_decimation {
            global_best_loss = eval_single_genome_ms_ex(
                &global_best_genome,
                samples,
                ref_feats,
                win_f_opt,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                coord_aa_decimation,
                false,
            );
        }
        coord_cache.insert(
            genome_cache_key(&global_best_genome, voices_mode, multispeed),
            global_best_loss,
        );
        let (coord_l, coord_g) = coordinate_descent_polish(
            global_best_genome,
            global_best_loss,
            &mut coord_cache,
            samples,
            ref_feats,
            win_f_opt,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            opts,
            coord_aa_decimation,
        );
        if coord_l < global_best_loss {
            global_best_loss = coord_l;
            global_best_genome = coord_g;
        }
    }

    if !samples.is_empty() {
        let canon_aa = aa_decimation;
        let canon_l = eval_single_genome_ms_ex(
            &global_best_genome,
            samples,
            ref_feats,
            win_f_opt,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            canon_aa,
            false,
        );
        if canon_l.is_finite() {
            global_best_loss = canon_l;
        }
    }

    (global_best_genome, global_best_filter, global_best_loss)
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn coordinate_descent_polish_ex(
    init_genome: SidGenome,
    init_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    aa_decimation: bool,
) -> (f32, SidGenome) {
    let mut eval_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
    eval_cache.insert(
        genome_cache_key(&init_genome, voices_mode, multispeed),
        init_loss,
    );
    coordinate_descent_polish(
        init_genome,
        init_loss,
        &mut eval_cache,
        samples,
        ref_feats,
        section_filter,
        voices_mode,
        multispeed,
        brightness,
        renderer,
        opts,
        aa_decimation,
    )
}

#[inline]
fn finalize_coord_adsr(c: &mut SidGenome, ms: i32) {
    enforce_nohr_noise_invariant(c, ms);
    clamp_cmd_setsr_invariant(c);
}

fn push_coord_a_cands(best: &SidGenome, ax: usize, ms: i32, out: &mut Vec<(usize, SidGenome)>) {
    for a in 0u8..=11u8 {
        let mut c = *best;
        c.ad = (a << 4) | (c.ad & 0x0F);
        finalize_coord_adsr(&mut c, ms);
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_d_cands(best: &SidGenome, ax: usize, ms: i32, out: &mut Vec<(usize, SidGenome)>) {
    if ((best.sr >> 4) & 0x0F) < 15 {
        for d in 0u8..=15u8 {
            let mut c = *best;
            c.ad = (c.ad & 0xF0) | d;
            finalize_coord_adsr(&mut c, ms);
            if c != *best {
                out.push((ax, c));
            }
        }
    }
}

fn push_coord_s_cands(best: &SidGenome, ax: usize, ms: i32, out: &mut Vec<(usize, SidGenome)>) {
    for s in 0u8..=15u8 {
        let mut c = *best;
        c.sr = (s << 4) | (c.sr & 0x0F);
        finalize_coord_adsr(&mut c, ms);
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_r_cands(best: &SidGenome, ax: usize, ms: i32, out: &mut Vec<(usize, SidGenome)>) {
    for r in 0u8..=15u8 {
        let mut c = *best;
        c.sr = (c.sr & 0xF0) | r;
        finalize_coord_adsr(&mut c, ms);
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_adsr_cands(
    best: &SidGenome,
    base_ax: usize,
    ms: i32,
    out: &mut Vec<(usize, SidGenome)>,
) {
    push_coord_a_cands(best, base_ax, ms, out);
    push_coord_d_cands(best, base_ax + 1, ms, out);
    push_coord_s_cands(best, base_ax + 2, ms, out);
    push_coord_r_cands(best, base_ax + 3, ms, out);
}

fn push_coord_onset_cands(
    best: &SidGenome,
    onset_modes: &[(u8, u8)],
    ax: usize,
    ms: i32,
    out: &mut Vec<(usize, SidGenome)>,
) {
    for &(gt, fw) in onset_modes {
        let mut c = *best;
        c.gatetimer = gt;
        c.firstwave = fw;
        finalize_coord_adsr(&mut c, ms);
        if c != *best {
            out.push((ax, c));
        }
    }
}

#[inline]
fn pt_safe_pw_bounds(g: &SidGenome) -> (i32, i32) {
    let n = (g.wt_len as usize).min(16);
    let has_comb = (0..n).any(|i| {
        let hi = g.wt_wave[i] & 0xF0;
        hi == 0x50 || hi == 0x60 || hi == 0x70
    });
    if has_comb {
        (0x0200, 0x07E0)
    } else {
        (0x0040, 0x0E40)
    }
}

#[inline]
fn encode_pt_abs_pw(pw: u16) -> (u8, u8) {
    let clamped = pw & 0x0FFF;
    (0x80 | (((clamped >> 8) & 0x0F) as u8), (clamped & 0xFF) as u8)
}

#[inline]
fn decode_pt_abs_pw(b_l: u8, b_r: u8) -> u16 {
    (((b_l & 0x0F) as u16) << 8) | (b_r as u16)
}

/// Generates targeted multi-row pulse table (`pt_len`, `pt_l`, `pt_r`, `pt_loop`) candidates.
/// Strictly guarded by `genome_uses_pulse(best)` so triangle/saw/noise-only patches pay zero cost.
/// Never emits stalling (`pt_l == 0x00`) or premature-terminator (`pt_l == 0xFF`) rows inside `0..pt_len`.
pub(super) fn push_coord_pt_table_cands(
    best: &SidGenome,
    ms: i32,
    ax: usize,
    out: &mut Vec<(usize, SidGenome)>,
) {
    if !genome_uses_pulse(best) {
        return;
    }
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let (pw_lo, pw_hi) = pt_safe_pw_bounds(best);
    let pt_len = (best.pt_len as usize).min(16);

    if pt_len == 0 {
        let pw0 = (best.pt_init as i32).clamp(pw_lo, pw_hi) as u16;
        let span = (pw_hi - pw_lo).max(0x0100);
        let jump = (span / 3).clamp(0x0080, 0x0380);
        let pw_hi_j = ((pw0 as i32) + jump).clamp(pw_lo, pw_hi) as u16;
        let pw_lo_j = ((pw0 as i32) - jump).clamp(pw_lo, pw_hi) as u16;
        let t_fast = ((2.0 * ms_scale).round() as i32).clamp(1, 16) as u8;
        let t_mid = ((4.0 * ms_scale).round() as i32).clamp(2, 24) as u8;

        let push_rows = |rows: &[(u8, u8)], pt_loop: i8, out: &mut Vec<(usize, SidGenome)>| {
            let mut c = *best;
            c.pt_l = [0u8; 16];
            c.pt_r = [0u8; 16];
            for (i, &(l, r)) in rows.iter().enumerate() {
                c.pt_l[i] = l;
                c.pt_r[i] = r;
            }
            c.pt_len = rows.len() as u8;
            c.pt_loop = pt_loop;
            if c != *best {
                out.push((ax, c));
            }
        };

        let r0 = encode_pt_abs_pw(pw0);
        let r_hi = encode_pt_abs_pw(pw_hi_j);
        let r_lo = encode_pt_abs_pw(pw_lo_j);

        // 2-row fast PW attack ramp (up / down)
        push_rows(&[r0, (t_fast, 24i8 as u8)], -1, out);
        push_rows(&[r0, (t_fast, (-24i8) as u8)], -1, out);
        // 3-row hard PW burst jump (bright->base, narrow->base)
        if pw_hi_j != pw0 {
            push_rows(&[r_hi, (t_fast, 0), r0], -1, out);
        }
        if pw_lo_j != pw0 {
            push_rows(&[r_lo, (t_fast, 0), r0], -1, out);
        }
        // 4-row looped alternating PW shimmer (step / ramp)
        if pw_hi_j != pw0 {
            push_rows(&[r0, (t_mid, 12i8 as u8), r_hi, (t_mid, (-12i8) as u8)], 0, out);
        }
        if pw_lo_j != pw0 {
            push_rows(&[r0, (t_mid, (-12i8) as u8), r_lo, (t_mid, 12i8 as u8)], 0, out);
        }
        return;
    }

    // Active multi-row PT: mutate each active row directly instead of dead pt_init/pt_lfo fields.
    for i in 0..pt_len {
        let bl = best.pt_l[i];
        let br = best.pt_r[i];
        if (0x80..0xFF).contains(&bl) {
            let cur_pw = decode_pt_abs_pw(bl, br) as i32;
            for &dp in &[-256i32, -96, -32, 32, 96, 256] {
                let next_pw = (cur_pw + dp).clamp(pw_lo, pw_hi) as u16;
                if next_pw != cur_pw as u16 {
                    let (nl, nr) = encode_pt_abs_pw(next_pw);
                    let mut c = *best;
                    c.pt_l[i] = nl;
                    c.pt_r[i] = nr;
                    out.push((ax, c));
                }
            }
        } else if (1..=0x7F).contains(&bl) {
            let cur_t = bl as i32;
            let cur_d = (br as i8) as i32;
            for &dt in &[-2i32, 2] {
                let next_t = (cur_t + dt).clamp(1, 64) as u8;
                if next_t != bl {
                    let mut c = *best;
                    c.pt_l[i] = next_t;
                    out.push((ax, c));
                }
            }
            for &dd in &[-16i32, -8, -4, 4, 8, 16] {
                let next_d = (cur_d + dd).clamp(-48, 48) as i8;
                if next_d as u8 != br {
                    let mut c = *best;
                    c.pt_r[i] = next_d as u8;
                    out.push((ax, c));
                }
            }
        }
    }
    // Loop target toggle (one-shot vs loop-from-0 vs loop-from-2)
    for &lt in &[-1i8, 0, 2] {
        if lt != best.pt_loop && (lt < 0 || (lt as usize) < pt_len) {
            let mut c = *best;
            c.pt_loop = lt;
            out.push((ax, c));
        }
    }
    // Collapse back to static/LFO table if it beats the multi-row table
    let mut c_flat = *best;
    c_flat.pt_len = 0;
    c_flat.pt_loop = -1;
    c_flat.pt_l = [0u8; 16];
    c_flat.pt_r = [0u8; 16];
    if (0x80..0xFF).contains(&best.pt_l[0]) {
        c_flat.pt_init = decode_pt_abs_pw(best.pt_l[0], best.pt_r[0]);
    }
    sanitize_pulsetable(&mut c_flat);
    out.push((ax, c_flat));
}

fn push_coord_pw_cands(
    best: &SidGenome,
    offsets: &[i32],
    ax: usize,
    out: &mut Vec<(usize, SidGenome)>,
) {
    for &d in offsets {
        let mut c = *best;
        c.pt_init = ((c.pt_init as i32) + d).clamp(0x0040, 0x0FC0) as u16;
        sanitize_pulsetable(&mut c);
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_lfo_speed_cands(
    best: &SidGenome,
    default_lt: u8,
    ax: usize,
    out: &mut Vec<(usize, SidGenome)>,
) {
    let cur_ls = best.pt_lfo_speed as i32;
    for &v in &[
        0i32, cur_ls - 8, cur_ls - 4, cur_ls - 2, cur_ls - 1, cur_ls + 1, cur_ls + 2, cur_ls + 4,
        cur_ls + 8,
    ] {
        let mut c = *best;
        let s_new = v.clamp(0, 28) as u8;
        c.pt_lfo_speed = s_new;
        if s_new > 0 && c.pt_lfo_ticks < 2 {
            c.pt_lfo_ticks = default_lt;
        }
        sanitize_pulsetable(&mut c);
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_lfo_ticks_cands(best: &SidGenome, ax: usize, out: &mut Vec<(usize, SidGenome)>) {
    let cur_lt = best.pt_lfo_ticks as i32;
    for &d in &[-16i32, -8, -4, -2, 2, 4, 8, 16] {
        let mut c = *best;
        c.pt_lfo_ticks = (cur_lt + d).clamp(2, 127) as u8;
        sanitize_pulsetable(&mut c);
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_pt_att_ticks_cands(best: &SidGenome, ax: usize, out: &mut Vec<(usize, SidGenome)>) {
    let cur_at = best.pt_att_ticks as i32;
    for &v in &[
        0i32, cur_at - 8, cur_at - 4, cur_at - 2, cur_at - 1, cur_at + 1, cur_at + 2, cur_at + 4,
        cur_at + 8,
    ] {
        let mut c = *best;
        c.pt_att_ticks = v.clamp(0, 127) as u8;
        if c.pt_att_ticks == 0 {
            c.pt_att_delta = 0;
        }
        sanitize_pulsetable(&mut c);
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_pt_att_delta_cands(best: &SidGenome, ax: usize, out: &mut Vec<(usize, SidGenome)>) {
    let cur_ad = best.pt_att_delta as i32;
    for &d in &[-12i32, -8, -4, -2, 2, 4, 8, 12] {
        let mut c = *best;
        c.pt_att_delta = (cur_ad + d).clamp(-32, 32) as i8;
        sanitize_pulsetable(&mut c);
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_vibdelay_cands(
    best: &SidGenome,
    max_vd: i32,
    ax: usize,
    out: &mut Vec<(usize, SidGenome)>,
) {
    let mut c_off = *best;
    clear_vibrato(&mut c_off);
    if c_off != *best {
        out.push((ax, c_off));
    }
    let cur_vd = best.vibdelay as i32;
    for &d in &[-8i32, -4, -2, 2, 4, 8] {
        let next_vd = (cur_vd + d).clamp(1, max_vd);
        if next_vd == cur_vd {
            continue;
        }
        let mut c = *best;
        c.has_vib = 1;
        c.vibdelay = next_vd as u8;
        if c != *best {
            out.push((ax, c));
        }
    }
}

fn push_coord_vib_grid_cands(
    best: &SidGenome,
    ms: i32,
    ax: usize,
    out: &mut Vec<(usize, SidGenome)>,
) {
    let bit7 = best.vib_cmp & 0x80;
    for (cmp, sh) in super::eval::physical_vibrato_grid(ms, bit7) {
        let mut c = *best;
        c.vib_cmp = cmp;
        c.vib_shift = sh;
        if c != *best {
            out.push((ax, c));
        }
    }
}

#[inline]
fn find_active_wt_wave_idx(g: &SidGenome) -> Option<usize> {
    let wt_len = (g.wt_len as usize).min(16);
    if wt_len == 0 {
        return Some(0);
    }
    (0..wt_len).rfind(|&i| is_wt_active_wave_row(g.wt_wave[i], g.wt_note[i]).is_some())
}

/// Writes `new_wave` into active row `bi` (supporting direct waveform rows and `0xF7` SETWAVE rows),
/// clears fixed-pitch noise notes (`>= 0x81`) when switching noise -> tonal on direct rows, and
/// updates any paired trailing early-GateOff row (`wave & 0xFE`) in lockstep for both direct and
/// `0xF7` encodings.
#[inline]
fn apply_wt_wave_with_gateoff_lockstep(g: &mut SidGenome, bi: usize, new_wave: u8) {
    if g.wt_len == 0 {
        g.wt_len = 1;
        g.wt_loop = -1;
        g.wt_note[0] = 0x00;
    }
    let old_wave = if g.wt_wave[bi] == 0xF7 {
        g.wt_note[bi]
    } else {
        g.wt_wave[bi]
    };
    if g.wt_wave[bi] == 0xF7 {
        g.wt_note[bi] = new_wave;
    } else {
        g.wt_wave[bi] = new_wave;
        // Coupled (wave, note) reset: switching noise -> tonal must clear fixed-pitch noise note >= 0x81
        if (new_wave & 0x80) == 0 && g.wt_note[bi] >= 0x81 {
            g.wt_note[bi] = 0x00;
        }
    }
    let cur_len = (g.wt_len as usize).min(16);
    for j in (bi + 1)..cur_len {
        let tw = g.wt_wave[j];
        let tn = g.wt_note[j];
        if is_wt_gateoff_row(tw, tn) {
            if tw == 0xF7 {
                if (tn & 0xFE) == (old_wave & 0xFE) {
                    g.wt_note[j] = new_wave & 0xFE;
                }
            } else if (tw & 0xFE) == (old_wave & 0xFE) {
                g.wt_wave[j] = new_wave & 0xFE;
            }
        }
    }
}

pub(super) fn push_coord_wave_cands(
    best: &SidGenome,
    wave_pool: &[u8],
    ax: usize,
    ms: i32,
    out: &mut Vec<(usize, SidGenome)>,
) -> Option<usize> {
    let base_idx = find_active_wt_wave_idx(best);
    if let Some(bi) = base_idx {
        for &w in wave_pool {
            let mut c = *best;
            apply_wt_wave_with_gateoff_lockstep(&mut c, bi, w);
            sanitize_pulsetable(&mut c);
            finalize_coord_adsr(&mut c, ms);
            if c != *best {
                out.push((ax, c));
            }
        }
    }
    base_idx
}

struct EarlyGateOffLandmarks {
    knee_f: usize,
    half_f: usize,
    qtr_f: usize,
    min_gate_f: usize,
    est_rel_nibble: u8,
}

fn estimate_early_gateoff_landmarks(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
) -> Option<EarlyGateOffLandmarks> {
    let n = ref_feats.len();
    if n == 0 {
        return None;
    }
    let mut valid_count = 0usize;
    let mut knees: Vec<usize> = Vec::with_capacity(n);
    let mut halves: Vec<usize> = Vec::with_capacity(n);
    let mut qtrs: Vec<usize> = Vec::with_capacity(n);
    let mut min_gate_f = usize::MAX;

    for (idx, rf) in ref_feats.iter().enumerate() {
        let rms = &rf.rms;
        let gate_f = match samples.get(idx) {
            Some(s) if s.gate_sec > 0.0 => {
                let sg = (s.gate_sec as f64 * PAL_FPS).round() as usize;
                rf.gate_frames.min(rms.len()).min(sg)
            }
            _ => rf.gate_frames.min(rms.len()),
        };
        if gate_f < 6 {
            continue;
        }
        let peak = rms[..gate_f].iter().copied().fold(0.0f32, f32::max);
        if peak <= 1e-4 {
            continue;
        }
        valid_count += 1;

        let late_span = (gate_f / 4).max(2);
        let late_start = gate_f.saturating_sub(late_span);
        let late_rms = rms[late_start..gate_f].iter().sum::<f32>() / (gate_f - late_start) as f32;
        let late_ratio = late_rms / peak;
        let early_ref = rf.sust_early_rms.max(peak);

        if late_ratio > 0.60 || rf.sust_late_rms > early_ref * 0.72 {
            continue;
        }

        let rise_f = rf.rise_frame.min(gate_f.saturating_sub(3));
        let search_end = gate_f.saturating_sub(1);
        let Some(rel_half) = rms[rise_f..search_end].iter().position(|&v| v <= 0.50 * peak) else {
            continue;
        };
        let half_f = (rise_f + rel_half).clamp(1, search_end);
        let knee_f = rms[rise_f..=half_f]
            .iter()
            .position(|&v| v <= 0.80 * peak)
            .map(|p| (rise_f + p).clamp(1, half_f))
            .unwrap_or_else(|| rise_f.max(1));
        let qtr_f = rms[half_f..search_end]
            .iter()
            .position(|&v| v <= 0.25 * peak)
            .map(|p| (half_f + p).clamp(half_f, search_end))
            .unwrap_or(half_f);

        knees.push(knee_f);
        halves.push(half_f);
        qtrs.push(qtr_f);
        min_gate_f = min_gate_f.min(gate_f);
    }

    if valid_count == 0 || knees.len() * 2 <= valid_count {
        return None;
    }

    knees.sort_unstable();
    halves.sort_unstable();
    qtrs.sort_unstable();
    let mid = knees.len() / 2;
    let knee_f = knees[mid];
    let half_f = halves[mid];
    let qtr_f = qtrs[mid];

    // Convert the median 0.80 -> 0.25 drop span (in 50 Hz PAL frames) into the nearest hardware
    // SID Release nibble using SID_ATT_MS_TBL (full SID Decay/Release ≈ 3 * Attack ms; 0.80->0.25 ≈ 0.5 of full).
    let drop_frames = qtr_f.saturating_sub(knee_f).max(1) as f64;
    let drop_ms = drop_frames * (1000.0 / PAL_FPS);
    let est_att_ms = (drop_ms / 0.5) / 3.0;
    let mut est_rel_nibble = 0u8;
    let mut best_log_err = f64::INFINITY;
    for (r, &att_ms) in crate::sid_model::SID_ATT_MS_TBL.iter().enumerate() {
        let err = (est_att_ms.max(1e-3).ln() - att_ms.ln()).abs();
        if err < best_log_err {
            best_log_err = err;
            est_rel_nibble = r as u8;
        }
    }

    Some(EarlyGateOffLandmarks {
        knee_f,
        half_f,
        qtr_f,
        min_gate_f,
        est_rel_nibble,
    })
}

#[inline]
fn wt_prefix_ticks(firstwave: u8, rows: &[(u8, u8)]) -> usize {
    let mut ticks = usize::from(firstwave < 0xFE);
    for &(w, _n) in rows {
        if (0x00..=0x0F).contains(&w) {
            ticks += (w as usize) + 1;
        } else {
            ticks += 1;
        }
    }
    ticks
}

#[inline]
fn encode_wt_delay_rows(mut ticks: usize, max_rows: usize) -> Option<Vec<(u8, u8)>> {
    let mut rows = Vec::new();
    while ticks > 0 {
        if rows.len() >= max_rows {
            return None;
        }
        let chunk = ticks.min(16);
        rows.push(((chunk - 1) as u8, 0x80));
        ticks -= chunk;
    }
    Some(rows)
}

#[inline]
fn is_wt_gateoff_row(w: u8, n: u8) -> bool {
    ((0x10..0xE0).contains(&w) && (w & 0x01) == 0)
        || (w == 0xF7 && (0x10..0xE0).contains(&n) && (n & 0x01) == 0)
}

#[inline]
fn is_wt_active_wave_row(w: u8, n: u8) -> Option<u8> {
    if (0x10..0xE0).contains(&w) && (w & 0x01) != 0 {
        Some(w)
    } else if w == 0xF7 && (0x10..0xE0).contains(&n) && (n & 0x01) != 0 {
        Some(n)
    } else {
        None
    }
}

/// Generates targeted, signal-proportional early GateOff (`wave & 0xFE`) wavetable candidates.
/// Fires ONLY when `ref_feats` decay meaningfully before `gate_frames` (zero extra candidates on
/// flat/sustained references). Leaves `max_gate_sec` untouched, enforces `wt_len <= 16` and
/// `wt_loop = -1` (never inside an infinite WT loop), preserves `0xF5`/`0xF6`/`0xF7` commands and
/// meaningful `0x80` delay rows, and calls `finalize_coord_adsr`.
pub(super) fn push_coord_early_gateoff_cands(
    best: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    ms: i32,
    ax: usize,
    out: &mut Vec<(usize, SidGenome)>,
) {
    let Some(lm) = estimate_early_gateoff_landmarks(samples, ref_feats) else {
        return;
    };
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let gt_sub = if (best.gatetimer & 0x40) == 0 {
        (best.gatetimer & 0x3F) as usize
    } else {
        0
    };
    let raw_gate_ticks = ((lm.min_gate_f as f64 * ms_scale).round() as usize).saturating_sub(gt_sub);
    if raw_gate_ticks < 4 {
        return;
    }
    let max_safe_tick = raw_gate_ticks.saturating_sub(1);

    let wt_len = (best.wt_len as usize).min(16);
    // Never flatten a looped WT into a one-shot (`wt_loop = -1`).
    if best.wt_loop >= 0 {
        return;
    }
    let existing_off_idx = (0..wt_len).find(|&i| is_wt_gateoff_row(best.wt_wave[i], best.wt_note[i]));

    let (core_prefix, off_row, had_gateoff): (Vec<(u8, u8)>, (u8, u8), bool) =
        if let Some(oi) = existing_off_idx {
            // Never truncate re-attack/articulation rows that follow an existing GateOff row.
            if oi + 1 < wt_len {
                return;
            }
            let mut end = oi;
            // Strip only pure trailing `(0x00..=0x0F, 0x80)` delay rows immediately before GateOff;
            // keep any `0xF5`/`0xF6`/`0xF7` command or non-`0x80` delay row intact.
            while end > 0 && (0x00..=0x0F).contains(&best.wt_wave[end - 1]) && best.wt_note[end - 1] == 0x80 {
                end -= 1;
            }
            let prefix = (0..end)
                .map(|i| (best.wt_wave[i], best.wt_note[i]))
                .collect();
            (prefix, (best.wt_wave[oi], best.wt_note[oi]), true)
        } else {
            let mut prefix: Vec<(u8, u8)> = Vec::with_capacity(wt_len.max(1));
            if wt_len == 0 {
                let init_w = if (0x10..0xE0).contains(&best.firstwave) {
                    best.firstwave | 0x01
                } else {
                    0x41
                };
                prefix.push((init_w, 0x00));
            } else {
                for i in 0..wt_len {
                    let w = best.wt_wave[i];
                    // Never append unreachable rows after a WT jump (0xF8) or stop (0xFE).
                    if w == 0xF8 || w == 0xFE {
                        return;
                    }
                    prefix.push((w, best.wt_note[i]));
                }
            }
            let Some(last_active_w) = prefix
                .iter()
                .rev()
                .find_map(|&(w, n)| is_wt_active_wave_row(w, n))
            else {
                return;
            };
            (prefix, (last_active_w & 0xFE, 0x80), false)
        };

    if core_prefix.is_empty() || core_prefix.len() + 1 > 16 {
        return;
    }

    let prefix_ticks = wt_prefix_ticks(best.firstwave, &core_prefix);
    if prefix_ticks >= max_safe_tick {
        return;
    }
    let max_delay_rows = 16 - core_prefix.len() - 1;

    let raw_pal_targets = [
        (lm.knee_f * 3 / 4).max(1),
        lm.knee_f.saturating_sub(1).max(1),
        lm.knee_f,
        ((lm.knee_f + lm.half_f) / 2).max(1),
        lm.half_f,
        lm.qtr_f,
    ];
    let mut tick_targets: Vec<usize> = Vec::with_capacity(raw_pal_targets.len());
    for pal_f in raw_pal_targets {
        let t = ((pal_f as f64 * ms_scale).round() as usize).clamp(prefix_ticks, max_safe_tick - 1);
        if !tick_targets.contains(&t) {
            tick_targets.push(t);
        }
    }

    let knee_tick = ((lm.knee_f as f64 * ms_scale).round() as usize).clamp(prefix_ticks, max_safe_tick - 1);
    let knee_m1_tick =
        ((lm.knee_f.saturating_sub(1).max(1) as f64 * ms_scale).round() as usize).clamp(prefix_ticks, max_safe_tick - 1);

    let push_unique = |mut c: SidGenome, out: &mut Vec<(usize, SidGenome)>| {
        finalize_coord_adsr(&mut c, ms);
        if c != *best && !out.iter().any(|(_, existing)| *existing == c) {
            out.push((ax, c));
        }
    };

    let build_cand = |target_tick: usize, sr_override: Option<u8>| -> Option<SidGenome> {
        let delay_ticks = target_tick.saturating_sub(prefix_ticks);
        let delay_rows = encode_wt_delay_rows(delay_ticks, max_delay_rows)?;
        let total_len = core_prefix.len() + delay_rows.len() + 1;
        if total_len > 16 {
            return None;
        }
        let mut c = *best;
        c.wt_wave = [0u8; 16];
        c.wt_note = [0u8; 16];
        let mut pos = 0usize;
        for &(w, n) in &core_prefix {
            c.wt_wave[pos] = w;
            c.wt_note[pos] = n;
            pos += 1;
        }
        for &(w, n) in &delay_rows {
            c.wt_wave[pos] = w;
            c.wt_note[pos] = n;
            pos += 1;
        }
        c.wt_wave[pos] = off_row.0;
        c.wt_note[pos] = off_row.1;
        c.wt_len = total_len as u8;
        c.wt_loop = -1;
        if let Some(sr) = sr_override {
            c.sr = sr;
        }
        Some(c)
    };

    for &t in &tick_targets {
        if let Some(c) = build_cand(t, None) {
            push_unique(c, out);
        }
        if !had_gateoff && (t == knee_tick || t == knee_m1_tick) {
            let cur_s = (best.sr >> 4) & 0x0F;
            let cur_r = best.sr & 0x0F;
            if lm.est_rel_nibble != cur_r {
                let coupled_sr = (cur_s << 4) | lm.est_rel_nibble;
                if let Some(c) = build_cand(t, Some(coupled_sr)) {
                    push_unique(c, out);
                }
            }
            // Bridge single-stage Decay seeds (S < 12) directly to hold + early GateOff Release.
            if cur_s < 12 {
                let hold_sr = 0xF0 | lm.est_rel_nibble;
                if let Some(c) = build_cand(t, Some(hold_sr)) {
                    push_unique(c, out);
                }
            }
        }
    }

    // When an early GateOff already exists, also offer reverting to the non-GateOff prefix
    // so coordinate descent can cleanly undo an unproductive GateOff.
    if had_gateoff && core_prefix.iter().any(|&(w, n)| is_wt_active_wave_row(w, n).is_some()) {
        let mut c = *best;
        c.wt_wave = [0u8; 16];
        c.wt_note = [0u8; 16];
        for (i, &(w, n)) in core_prefix.iter().enumerate() {
            c.wt_wave[i] = w;
            c.wt_note[i] = n;
        }
        c.wt_len = core_prefix.len() as u8;
        c.wt_loop = -1;
        push_unique(c, out);
    }
}

fn collect_best_per_axis<const N: usize>(
    tagged: &[(usize, SidGenome)],
    eval_cache: &HashMap<GenomeCacheKey, f32>,
    voices_mode: i32,
    multispeed: i32,
    best_loss: f32,
) -> [(f32, Option<SidGenome>); N] {
    let mut axis_best: [(f32, Option<SidGenome>); N] = [(best_loss, None); N];
    for &(ax, cg) in tagged {
        let l = eval_cache
            .get(&genome_cache_key(&cg, voices_mode, multispeed))
            .copied()
            .unwrap_or(f32::INFINITY);
        if l < axis_best[ax].0 {
            axis_best[ax] = (l, Some(cg));
        }
    }
    axis_best
}

fn merge_adsr_axis_bests(
    best: &SidGenome,
    a_opt: Option<SidGenome>,
    d_opt: Option<SidGenome>,
    s_opt: Option<SidGenome>,
    r_opt: Option<SidGenome>,
    ms: i32,
) -> SidGenome {
    let mut out = *best;
    if let Some(g) = a_opt {
        out.ad = (g.ad & 0xF0) | (out.ad & 0x0F);
    }
    if let Some(g) = d_opt {
        out.ad = (out.ad & 0xF0) | (g.ad & 0x0F);
    }
    if let Some(g) = s_opt {
        out.sr = (g.sr & 0xF0) | (out.sr & 0x0F);
    }
    if let Some(g) = r_opt {
        out.sr = (out.sr & 0xF0) | (g.sr & 0x0F);
    }
    finalize_coord_adsr(&mut out, ms);
    out
}

#[allow(clippy::too_many_arguments)]
fn eval_coord_combo_cands(
    best: &SidGenome,
    raw_combos: &[SidGenome],
    eval_cache: &mut HashMap<GenomeCacheKey, f32>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decimation: bool,
    use_par: bool,
    round_best_g: &mut SidGenome,
    round_best_l: &mut f32,
) {
    let mut combos = Vec::with_capacity(raw_combos.len());
    for &cg in raw_combos {
        if cg != *best && !combos.contains(&cg) {
            combos.push(cg);
        }
    }
    if !combos.is_empty() {
        let (cg, cl) = eval_population_cached(
            &combos,
            eval_cache,
            None,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decimation,
            use_par,
        );
        if cl < *round_best_l {
            *round_best_l = cl;
            *round_best_g = cg;
        }
    }
}

#[allow(clippy::too_many_arguments)]
pub(super) fn coordinate_descent_polish(
    init_genome: SidGenome,
    init_loss: f32,
    eval_cache: &mut HashMap<GenomeCacheKey, f32>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    aa_decimation: bool,
) -> (f32, SidGenome) {
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let mut best = init_genome;
    let mut best_loss = init_loss;
    report_subprogress(SUBSTAGE_COORD_POLISH, 0, 1, 1, best_loss);

    let mut eval_axis = |tagged: Vec<(usize, SidGenome)>, cur_best: &mut SidGenome, cur_loss: &mut f32| -> bool {
        if tagged.is_empty() {
            return false;
        }
        let cands: Vec<SidGenome> = tagged.into_iter().map(|(_, c)| c).collect();
        let (cg, cl) = eval_population_cached(
            &cands,
            eval_cache,
            None,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decimation,
            should_use_rayon(opts.max_inner_threads),
        );
        if cl < *cur_loss {
            *cur_loss = cl;
            *cur_best = cg;
            true
        } else {
            false
        }
    };

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);
    let onset_modes = [(gt_hr, 0x09u8), (gt_hr, 0xFFu8), (gt_nohr, 0xFFu8)];
    let coalesce_cuda = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());
    let use_par = should_use_rayon(opts.max_inner_threads);

    let max_note_frames = max_rendered_note_frames(samples, ref_feats, multispeed);
    let max_vd = max_note_frames.clamp(1, 220);
    let default_lt = ((28.0 * ms_scale).round() as i32).clamp(2, 127) as u8;
    canonicalize_dead_vibrato(&mut best, max_note_frames);

    if coalesce_cuda {
        let pw_offsets = [
            -384i32, -256, -192, -128, -96, -64, -48, -32, -24, -16, -8, -4, 4, 8, 16, 24, 32,
            48, 64, 96, 128, 192, 256, 384,
        ];

        // All-Axis 1-Shot Coalesced Block-Coordinate Polish: evaluate ALL single-axis neighbors
        // simultaneously in 1 GPU batch, then test combined non-conflicting axis improvements.
        for _round in 0..3 {
            let mut tagged: Vec<(usize, SidGenome)> = Vec::with_capacity(140);
            push_coord_adsr_cands(&best, 0, ms, &mut tagged);
            push_coord_onset_cands(&best, &onset_modes, 4, ms, &mut tagged);
            if genome_uses_pulse(&best) {
                if best.pt_len == 0 {
                    push_coord_pw_cands(&best, &pw_offsets, 5, &mut tagged);
                    push_coord_lfo_speed_cands(&best, default_lt, 6, &mut tagged);
                    if best.pt_lfo_speed > 0 {
                        push_coord_lfo_ticks_cands(&best, 7, &mut tagged);
                    }
                    if best.pt_att_ticks > 0 {
                        push_coord_pt_att_ticks_cands(&best, 8, &mut tagged);
                        push_coord_pt_att_delta_cands(&best, 9, &mut tagged);
                    }
                }
                push_coord_pt_table_cands(&best, ms, 12, &mut tagged);
            }
            if best.vibdelay > 0 || best.has_vib != 0 {
                push_coord_vibdelay_cands(&best, max_vd, 10, &mut tagged);
                if (best.vibdelay as i32) <= max_note_frames {
                    push_coord_vib_grid_cands(&best, ms, 11, &mut tagged);
                }
            }
            push_coord_early_gateoff_cands(&best, samples, ref_feats, ms, 13, &mut tagged);
            if tagged.is_empty() {
                break;
            }
            let cands: Vec<SidGenome> = tagged.iter().map(|&(_, c)| c).collect();
            let (mut round_best_g, mut round_best_l) = eval_population_cached(
                &cands,
                eval_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                aa_decimation,
                use_par,
            );
            let axis_best =
                collect_best_per_axis::<14>(&tagged, eval_cache, voices_mode, multispeed, best_loss);
            if axis_best.iter().filter(|x| x.1.is_some()).count() >= 2 {
                let mut combo_adsr = merge_adsr_axis_bests(
                    &best,
                    axis_best[0].1,
                    axis_best[1].1,
                    axis_best[2].1,
                    axis_best[3].1,
                    ms,
                );
                if let Some(g) = axis_best[4].1 {
                    combo_adsr.gatetimer = g.gatetimer;
                    combo_adsr.firstwave = g.firstwave;
                    finalize_coord_adsr(&mut combo_adsr, ms);
                }

                let mut combo_mod = best;
                if let Some(g) = axis_best[12].1 {
                    combo_mod.pt_len = g.pt_len;
                    combo_mod.pt_loop = g.pt_loop;
                    combo_mod.pt_l = g.pt_l;
                    combo_mod.pt_r = g.pt_r;
                    if g.pt_len == 0 {
                        combo_mod.pt_init = g.pt_init;
                    }
                } else {
                    if let Some(g) = axis_best[5].1 {
                        combo_mod.pt_init = g.pt_init;
                    }
                    if let Some(g) = axis_best[6].1 {
                        combo_mod.pt_lfo_speed = g.pt_lfo_speed;
                        combo_mod.pt_lfo_ticks = g.pt_lfo_ticks;
                    }
                    if let Some(g) = axis_best[7].1 {
                        combo_mod.pt_lfo_ticks = g.pt_lfo_ticks;
                    }
                    if let Some(g) = axis_best[8].1 {
                        combo_mod.pt_att_ticks = g.pt_att_ticks;
                        combo_mod.pt_att_delta = g.pt_att_delta;
                    }
                    if let Some(g) = axis_best[9].1 {
                        combo_mod.pt_att_delta = g.pt_att_delta;
                    }
                }
                if let Some(g) = axis_best[10].1 {
                    combo_mod.has_vib = g.has_vib;
                    combo_mod.vibdelay = g.vibdelay;
                    if g.has_vib == 0 && g.vibdelay == 0 {
                        clear_vibrato(&mut combo_mod);
                    }
                }
                if combo_mod.has_vib != 0 || combo_mod.vibdelay > 0 {
                    if let Some(g) = axis_best[11].1 {
                        combo_mod.vib_cmp = g.vib_cmp;
                        combo_mod.vib_shift = g.vib_shift;
                    }
                }
                sanitize_pulsetable(&mut combo_mod);

                let mut combo_all = combo_adsr;
                combo_all.pt_init = combo_mod.pt_init;
                combo_all.pt_lfo_speed = combo_mod.pt_lfo_speed;
                combo_all.pt_lfo_ticks = combo_mod.pt_lfo_ticks;
                combo_all.pt_att_ticks = combo_mod.pt_att_ticks;
                combo_all.pt_att_delta = combo_mod.pt_att_delta;
                combo_all.pt_len = combo_mod.pt_len;
                combo_all.pt_loop = combo_mod.pt_loop;
                combo_all.pt_l = combo_mod.pt_l;
                combo_all.pt_r = combo_mod.pt_r;
                combo_all.has_vib = combo_mod.has_vib;
                combo_all.vibdelay = combo_mod.vibdelay;
                combo_all.vib_shift = combo_mod.vib_shift;
                combo_all.vib_cmp = combo_mod.vib_cmp;
                if let Some(g) = axis_best[13].1 {
                    combo_all.wt_len = g.wt_len;
                    combo_all.wt_loop = g.wt_loop;
                    combo_all.wt_wave = g.wt_wave;
                    combo_all.wt_note = g.wt_note;
                    if axis_best[2].1.is_none() && (g.sr & 0xF0) != (best.sr & 0xF0) {
                        combo_all.sr = (g.sr & 0xF0) | (combo_all.sr & 0x0F);
                    }
                    if axis_best[3].1.is_none() && (g.sr & 0x0F) != (best.sr & 0x0F) {
                        combo_all.sr = (combo_all.sr & 0xF0) | (g.sr & 0x0F);
                    }
                }
                sanitize_pulsetable(&mut combo_all);
                finalize_coord_adsr(&mut combo_all, ms);

                eval_coord_combo_cands(
                    &best,
                    &[combo_adsr, combo_mod, combo_all],
                    eval_cache,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decimation,
                    use_par,
                    &mut round_best_g,
                    &mut round_best_l,
                );
            }
            if round_best_l < best_loss {
                best_loss = round_best_l;
                best = round_best_g;
            } else {
                break;
            }
        }
        return (best_loss, best);
    }

    // CPU fallback: Pass 1 & 2 over ADSR nibbles + onset mode (early exit if no improvement)
    for _pass in 0..2 {
        let mut improved = false;
        let mut buf = Vec::with_capacity(16);
        push_coord_a_cands(&best, 0, ms, &mut buf);
        improved |= eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
        push_coord_d_cands(&best, 1, ms, &mut buf);
        improved |= eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
        push_coord_s_cands(&best, 2, ms, &mut buf);
        improved |= eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
        push_coord_r_cands(&best, 3, ms, &mut buf);
        improved |= eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
        push_coord_onset_cands(&best, &onset_modes, 4, ms, &mut buf);
        improved |= eval_axis(buf, &mut best, &mut best_loss);
        if !improved {
            break;
        }
    }

    // Continuous PW / LFO / multi-row PT / Vibrato polish
    if genome_uses_pulse(&best) {
        if best.pt_len == 0 {
            for step in [128i32, 32, 8] {
                let mut buf = Vec::with_capacity(6);
                let offsets = [-3 * step, -2 * step, -step, step, 2 * step, 3 * step];
                push_coord_pw_cands(&best, &offsets, 5, &mut buf);
                eval_axis(buf, &mut best, &mut best_loss);
            }

            let mut buf = Vec::with_capacity(10);
            push_coord_lfo_speed_cands(&best, default_lt, 6, &mut buf);
            eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);

            if best.pt_lfo_speed > 0 {
                push_coord_lfo_ticks_cands(&best, 7, &mut buf);
                eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
            }

            if best.pt_att_ticks > 0 {
                push_coord_pt_att_ticks_cands(&best, 8, &mut buf);
                eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
                if best.pt_att_ticks > 0 {
                    push_coord_pt_att_delta_cands(&best, 9, &mut buf);
                    eval_axis(buf, &mut best, &mut best_loss);
                }
            }
        }
        let mut pt_buf = Vec::new();
        push_coord_pt_table_cands(&best, ms, 12, &mut pt_buf);
        eval_axis(pt_buf, &mut best, &mut best_loss);
    }

    if best.vibdelay > 0 || best.has_vib != 0 {
        let mut buf = Vec::with_capacity(12);
        push_coord_vibdelay_cands(&best, max_vd, 10, &mut buf);
        eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
        if (best.vibdelay > 0 || best.has_vib != 0) && (best.vibdelay as i32) <= max_note_frames {
            push_coord_vib_grid_cands(&best, ms, 11, &mut buf);
            eval_axis(buf, &mut best, &mut best_loss);
        }
    }

    let mut go_buf = Vec::new();
    push_coord_early_gateoff_cands(&best, samples, ref_feats, ms, 13, &mut go_buf);
    eval_axis(go_buf, &mut best, &mut best_loss);

    canonicalize_dead_vibrato(&mut best, max_rendered_note_frames(samples, ref_feats, multispeed));
    (best_loss, best)
}

/// Focused 1-pass coordinate-descent polish at full rate (48 kHz) over base waveform `wt_w0`,
/// `ad`, `sr`, and `pt_init` [64, 16, 4].
#[allow(clippy::too_many_arguments)]
pub fn focused_48k_coord_polish(
    init_genome: SidGenome,
    init_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    section_filter: Option<&FilterSpec>,
    voices_mode: i32,
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, SidGenome) {
    let ms = multispeed.max(0);
    let aa_decimation = opts.enable_aa_decimation != 0;
    let mut eval_cache: HashMap<GenomeCacheKey, f32> = HashMap::new();
    eval_cache.insert(genome_cache_key(&init_genome, voices_mode, multispeed), init_loss);
    let mut best = init_genome;
    let mut best_loss = init_loss;
    report_subprogress(SUBSTAGE_COORD_POLISH, 0, 1, 1, best_loss);

    let mut eval_axis = |tagged: Vec<(usize, SidGenome)>, cur_best: &mut SidGenome, cur_loss: &mut f32| -> bool {
        if tagged.is_empty() {
            return false;
        }
        let cands: Vec<SidGenome> = tagged.into_iter().map(|(_, c)| c).collect();
        let (cg, cl) = eval_population_cached(
            &cands,
            &mut eval_cache,
            None,
            samples,
            ref_feats,
            section_filter,
            voices_mode,
            multispeed,
            brightness,
            renderer,
            aa_decimation,
            should_use_rayon(opts.max_inner_threads),
        );
        if cl < *cur_loss {
            *cur_loss = cl;
            *cur_best = cg;
            true
        } else {
            false
        }
    };

    let use_par = should_use_rayon(opts.max_inner_threads);
    let wave_pool = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
    let coalesce_cuda = voices_mode == 1
        && !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda.has_gpu_feature_extraction());

    if coalesce_cuda {
        let pw_offsets = [
            -192i32, -128, -64, -48, -32, -16, -12, -8, -4, 4, 8, 12, 16, 32, 48, 64, 128, 192,
        ];
        for _round in 0..2 {
            let mut tagged: Vec<(usize, SidGenome)> = Vec::with_capacity(84);
            let base_idx = push_coord_wave_cands(&best, &wave_pool, 0, ms, &mut tagged);
            push_coord_adsr_cands(&best, 1, ms, &mut tagged);
            if genome_uses_pulse(&best) {
                if best.pt_len > 0 {
                    push_coord_pt_table_cands(&best, ms, 5, &mut tagged);
                } else {
                    push_coord_pw_cands(&best, &pw_offsets, 5, &mut tagged);
                }
            }
            if tagged.is_empty() {
                break;
            }
            let cands: Vec<SidGenome> = tagged.iter().map(|&(_, c)| c).collect();
            let (mut round_best_g, mut round_best_l) = eval_population_cached(
                &cands,
                &mut eval_cache,
                None,
                samples,
                ref_feats,
                section_filter,
                voices_mode,
                multispeed,
                brightness,
                renderer,
                aa_decimation,
                use_par,
            );
            let axis_best =
                collect_best_per_axis::<6>(&tagged, &eval_cache, voices_mode, multispeed, best_loss);
            if axis_best.iter().filter(|x| x.1.is_some()).count() >= 2 {
                let combo_adsr = merge_adsr_axis_bests(
                    &best,
                    axis_best[1].1,
                    axis_best[2].1,
                    axis_best[3].1,
                    axis_best[4].1,
                    ms,
                );
                let mut combo_all = combo_adsr;
                if let (Some(bi), Some(g)) = (base_idx, axis_best[0].1) {
                    let src_bi = bi.min((g.wt_len as usize).saturating_sub(1));
                    let new_wave = if g.wt_wave[src_bi] == 0xF7 {
                        g.wt_note[src_bi]
                    } else {
                        g.wt_wave[src_bi]
                    };
                    apply_wt_wave_with_gateoff_lockstep(&mut combo_all, bi, new_wave);
                }
                if let Some(g) = axis_best[5].1 {
                    combo_all.pt_init = g.pt_init;
                    combo_all.pt_len = g.pt_len;
                    combo_all.pt_loop = g.pt_loop;
                    combo_all.pt_l = g.pt_l;
                    combo_all.pt_r = g.pt_r;
                }
                sanitize_pulsetable(&mut combo_all);
                finalize_coord_adsr(&mut combo_all, ms);

                eval_coord_combo_cands(
                    &best,
                    &[combo_adsr, combo_all],
                    &mut eval_cache,
                    samples,
                    ref_feats,
                    section_filter,
                    voices_mode,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decimation,
                    use_par,
                    &mut round_best_g,
                    &mut round_best_l,
                );
            }
            if round_best_l < best_loss {
                best_loss = round_best_l;
                best = round_best_g;
            } else {
                break;
            }
        }
        return (best_loss, best);
    }

    // 1. Base / single-row waveform (wt_w0)
    let mut buf = Vec::with_capacity(16);
    push_coord_wave_cands(&best, &wave_pool, 0, ms, &mut buf);
    eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);

    // 2. Attack A (0..=11) & Decay D (0..=15)
    push_coord_a_cands(&best, 1, ms, &mut buf);
    eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
    push_coord_d_cands(&best, 2, ms, &mut buf);
    eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);

    // 3. Sustain S (0..=15) & Release R (0..=15)
    push_coord_s_cands(&best, 3, ms, &mut buf);
    eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
    push_coord_r_cands(&best, 4, ms, &mut buf);
    eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);

    // 4. Pulse width pt_init (coarse-to-fine 64 / 16 / 4) or active multi-row PT
    if genome_uses_pulse(&best) {
        if best.pt_len > 0 {
            push_coord_pt_table_cands(&best, ms, 5, &mut buf);
            eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
        } else {
            for step in [64i32, 16, 4] {
                let offsets = [-3 * step, -2 * step, -step, step, 2 * step, 3 * step];
                push_coord_pw_cands(&best, &offsets, 5, &mut buf);
                eval_axis(std::mem::take(&mut buf), &mut best, &mut best_loss);
            }
        }
    }

    canonicalize_dead_vibrato(&mut best, max_rendered_note_frames(samples, ref_feats, multispeed));
    (best_loss, best)
}



pub fn compute_2note_boundary_stats(
    wav: &[f32],
    sr: u32,
    dur_sec: f64,
    p2_midi: Option<i32>,
    dc_wav: Option<&[f32]>,
) -> (f32, f32, f32, f32, f32, f32, f32, f32) {
    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let win_len = hop * 2;
    let n_frames = if wav.len() >= win_len {
        ((wav.len() - win_len) / hop + 1).max(4)
    } else {
        4
    };
    let req_len = (n_frames - 1) * hop + win_len;
    let mut wav_pad;
    let w_slice: &[f32] = if wav.len() < req_len {
        wav_pad = Vec::with_capacity(req_len);
        wav_pad.extend_from_slice(wav);
        wav_pad.resize(req_len, 0.0);
        &wav_pad
    } else {
        wav
    };

    let mut rms = Vec::with_capacity(n_frames);
    for f in 0..n_frames {
        let s0 = f * hop;
        let mut sum_sq = 0.0f32;
        for &v in &w_slice[s0..s0 + win_len] {
            sum_sq += v * v;
        }
        rms.push((sum_sq / win_len as f32 + 1e-8).sqrt());
    }

    let b = ((dur_sec * PAL_FPS).round() as usize).clamp(2, n_frames - 2);
    let f_n1_s = b.saturating_sub((((0.16f64).min(dur_sec * 0.45) * PAL_FPS).round() as usize).max(2));
    let f_dip0 = b.saturating_sub(1);
    let f_dip1 = n_frames.min(b + (((0.12f64).min(dur_sec * 0.40) * PAL_FPS).round() as usize).max(2));
    let f_n2_e0 = b.min(n_frames - 1);
    let f_n2_e1 = n_frames.min(b + (((0.16f64).min(dur_sec * 0.45) * PAL_FPS).round() as usize).max(2));
    let f_n2_l0 = ((1.45 * dur_sec * PAL_FPS).round() as usize).min(n_frames - 1);
    let f_n2_l1 = ((1.90 * dur_sec * PAL_FPS).round() as usize).min(n_frames).max(f_n2_l0 + 1);

    let mut pre_rms = if b > f_n1_s {
        rms[f_n1_s..b].iter().sum::<f32>() / (b - f_n1_s) as f32
    } else {
        rms[b.saturating_sub(1)]
    };
    let mut dip_rms = rms[f_dip0..f_dip1].iter().copied().fold(f32::INFINITY, f32::min);

    let s_b_hr = ((dur_sec * sr as f64).round() as usize)
        .clamp(32, wav.len().saturating_sub(16).max(32));
    let w10 = ((0.010 * sr as f64).round() as usize).max(32);
    let h5 = ((0.005 * sr as f64).round() as usize).max(16);
    if wav.len() > w10 {
        let d_lo = s_b_hr.saturating_sub((0.045f64.min(0.55 * dur_sec) * sr as f64).round() as usize);
        let d_hi = (wav.len() - w10).min(s_b_hr + (0.010 * sr as f64).round() as usize);
        if d_hi >= d_lo {
            let mut k = d_lo;
            while k <= d_hi {
                let mut sum_sq = 0.0f32;
                for &v in &wav[k..k + w10] {
                    sum_sq += v * v;
                }
                let r = (sum_sq / w10 as f32 + 1e-8).sqrt();
                if r < dip_rms {
                    dip_rms = r;
                }
                k += h5;
            }
        }
    }

    if dur_sec < 0.12 {
        let b1_s = s_b_hr.saturating_sub((0.90 * dur_sec * sr as f64).round() as usize);
        let b1_e = s_b_hr
            .saturating_sub((0.040f64.min(0.55 * dur_sec) * sr as f64).round() as usize)
            .max(b1_s + w10);
        if b1_e <= wav.len() && b1_e > b1_s + 16 {
            let mut sum_sq = 0.0f32;
            for &v in &wav[b1_s..b1_e] {
                sum_sq += v * v;
            }
            let body_rms = (sum_sq / (b1_e - b1_s) as f32 + 1e-8).sqrt();
            if body_rms > pre_rms {
                pre_rms = body_rms;
            }
        }
    }

    let n2_early = if f_n2_e1 > f_n2_e0 {
        rms[f_n2_e0..f_n2_e1].iter().sum::<f32>() / (f_n2_e1 - f_n2_e0) as f32
    } else {
        rms[f_n2_e0]
    };
    let n2_late = if f_n2_l1 > f_n2_l0 {
        rms[f_n2_l0..f_n2_l1].iter().sum::<f32>() / (f_n2_l1 - f_n2_l0) as f32
    } else {
        n2_early
    };
    let n2_jump = rms[f_n2_e0..f_n2_e1].iter().copied().fold(0.0f32, f32::max) / pre_rms.max(1e-6);

    let s_b = ((dur_sec * sr as f64).round() as usize)
        .clamp(32, wav.len().saturating_sub(16).max(32))
        .min(wav.len());
    let mut pre_end = s_b.saturating_sub((0.045f64.min(0.25 * dur_sec) * sr as f64).round() as usize).max(16).min(s_b);
    let mut pre_start = s_b.saturating_sub((0.18f64.min(0.65 * dur_sec) * sr as f64).round() as usize);
    if pre_end <= pre_start + 16 {
        pre_start = s_b.saturating_sub(s_b.min((0.12 * sr as f64).round() as usize));
        pre_end = s_b;
    }
    let n2_end = wav.len().min(s_b + ((0.025 * sr as f64).round() as usize).max(32));
    let n2_fast_end = wav.len().min(s_b + ((0.008 * sr as f64).round() as usize).max(32));

    let mut dc_win_sec = 0.006f64;
    if let Some(p2) = p2_midi {
        let f_p2 = 440.0 * 2.0f64.powf((p2 as f64 - 69.0) / 12.0);
        if f_p2 > 40.0 {
            dc_win_sec = (1.0 / f_p2).clamp(0.006, 0.025);
        }
    }
    let dc_win = ((dc_win_sec * sr as f64).round() as usize).max(32);

    let slice_rms_and_hf = |sl: &[f32]| -> (f32, f32) {
        let mut s_sq = 0.0f32;
        for &v in sl {
            s_sq += v * v;
        }
        let r = (s_sq / sl.len() as f32 + 1e-8).sqrt().max(1e-5);
        let mut d_sq = 0.0f32;
        for i in 0..sl.len().saturating_sub(1) {
            let d = sl[i + 1] - sl[i];
            d_sq += d * d;
        }
        let hf = (d_sq / sl.len().saturating_sub(1).max(1) as f32 + 1e-8).sqrt() / r;
        (r, hf)
    };

    let (n2_hf_ratio, n2_fast_burst, n2_dc_step) =
        if pre_end >= pre_start + 8 && n2_end >= s_b + 8 {
            let (rms_pre, hf_pre) = slice_rms_and_hf(&wav[pre_start..pre_end]);
            let (rms_n2, mut hf_n2) = slice_rms_and_hf(&wav[s_b..n2_end]);
            let mut fast_burst = rms_n2 / rms_pre;
            if n2_fast_end >= s_b + 8 {
                let (rms_n2_fast, hf_n2_fast) = slice_rms_and_hf(&wav[s_b..n2_fast_end]);
                hf_n2 = hf_n2.max(hf_n2_fast);
                fast_burst = fast_burst.max(rms_n2_fast / rms_pre);
            }
            let hf_ratio = hf_n2 / hf_pre.max(1e-4);

            let dc_sig = match dc_wav {
                Some(d) if d.len() == wav.len() => d,
                _ => wav,
            };
            let sl_pre_dc = &dc_sig[pre_start..pre_end];
            let mean_pre = sl_pre_dc.iter().sum::<f32>() / sl_pre_dc.len() as f32;
            let var_pre = sl_pre_dc
                .iter()
                .map(|&v| (v - mean_pre) * (v - mean_pre))
                .sum::<f32>()
                / sl_pre_dc.len() as f32;
            let ac_pre = var_pre.sqrt().max(1e-5);

            let mut dc_step = 0.0f32;
            if dc_sig.len() > dc_win {
                let dc_lo = s_b.saturating_sub((0.010 * sr as f64).round() as usize);
                let dc_hi = (dc_sig.len() - dc_win).min(s_b + (0.010 * sr as f64).round() as usize);
                let step_samp = ((0.001 * sr as f64).round() as usize).max(8);
                if dc_hi >= dc_lo {
                    let mut k = dc_lo;
                    while k <= dc_hi {
                        let m_k = dc_sig[k..k + dc_win].iter().sum::<f32>() / dc_win as f32;
                        let diff = (m_k - mean_pre).abs() / ac_pre;
                        if diff > dc_step {
                            dc_step = diff;
                        }
                        k += step_samp;
                    }
                }
            }
            (hf_ratio, fast_burst, dc_step)
        } else {
            (1.0, 1.0, 0.0)
        };

    let n1_all = &wav[..s_b];
    let n2_all = &wav[s_b..wav.len().min(s_b + s_b)];
    let n1_rms_all = if n1_all.len() >= 16 {
        (n1_all.iter().map(|&v| v * v).sum::<f32>() / n1_all.len() as f32 + 1e-8).sqrt().max(1e-5)
    } else {
        1.0
    };
    let n2_n1_rms_ratio = if n1_all.len() >= 16 && n2_all.len() >= 16 {
        (n2_all.iter().map(|&v| v * v).sum::<f32>() / n2_all.len() as f32 + 1e-8).sqrt() / n1_rms_all
    } else {
        1.0
    };

    let s_b2 = wav.len().min(s_b + s_b);
    let s_b3 = wav.len().min(s_b + s_b + s_b);
    let n3_all = &wav[s_b2..s_b3];
    let n3_n1_rms_ratio = if n1_all.len() >= 16 && n3_all.len() >= ((0.65 * s_b as f64).round() as usize).max(16) {
        (n3_all.iter().map(|&v| v * v).sum::<f32>() / n3_all.len() as f32 + 1e-8).sqrt() / n1_rms_all
    } else {
        n2_n1_rms_ratio
    };

    (
        dip_rms / pre_rms.max(1e-6),
        n2_early / n2_late.max(1e-6),
        n2_jump,
        n2_hf_ratio,
        n2_fast_burst,
        n2_dc_step,
        n2_n1_rms_ratio,
        n3_n1_rms_ratio,
    )
}

#[derive(Clone, Copy)]
pub struct LegatoRetriggerConfig {
    pub sample_rate: u32,
    pub is_6581: bool,
    pub multispeed: i32,
    pub brightness: f32,
}

pub fn refine_legato_retrigger(
    ref_wav: &[f32],
    sample: &NoteSample,
    genome: &SidGenome,
    filter: Option<&FilterSpec>,
    cfg: LegatoRetriggerConfig,
) -> SidGenome {
    let LegatoRetriggerConfig {
        sample_rate,
        is_6581,
        multispeed,
        brightness,
    } = cfg;
    if ref_wav.is_empty() {
        return *genome;
    }
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_audio_features(
        ref_wav,
        sr,
        sample.midi_pitch,
        Some(sample.gate_sec as f64),
        1.0,
    );

    let dur_2n = (sample.gate_sec as f64).clamp(0.12, 0.85);
    let total_3n = (3.0 * dur_2n + 0.35).min(4.2);
    let p1 = sample.midi_pitch;
    let p2 = (sample.midi_pitch + 2).min(95);
    let dyn_2n = (sample.velocity_dyn as f64).clamp(0.1, 1.0);

    // Construct 3-note reference envelope from ref_wav at 0, dur_2n, 2*dur_2n
    let n_3n = ((total_3n * sr as f64).round() as usize).max(128);
    let mut ref_3n = vec![0.0f32; n_3n];
    let step_samp = (dur_2n * sr as f64).round() as usize;
    for k in 0..3usize {
        let start = k * step_samp;
        if start >= n_3n {
            break;
        }
        let take = ref_wav.len().min(n_3n - start);
        for i in 0..take {
            ref_3n[start + i] += ref_wav[i];
        }
    }
    let (ref_dip, ref_n2el, ref_jump, ref_hf, ref_burst, ref_dc, ref_n2n1, ref_n3n1) =
        compute_2note_boundary_stats(&ref_3n, sr, dur_2n, Some(p2), Some(&ref_3n));
    let ref_n3n2 = ref_n3n1 / ref_n2n1.max(1e-4);

    let a_cur = (genome.ad >> 4) & 0x0F;
    let d_cur = genome.ad & 0x0F;
    let s_cur = (genome.sr >> 4) & 0x0F;
    let r_cur = genome.sr & 0x0F;

    let a_cands: Vec<u8> = if a_cur < 8 {
        vec![a_cur]
    } else {
        let mut a_set = HashSet::new();
        a_set.insert(a_cur);
        a_set.insert(a_cur.saturating_sub(1));
        a_set.insert(a_cur.saturating_sub(2));
        if a_cur >= 9 {
            let settled_as: Vec<u8> = (5..a_cur)
                .filter(|&a_i| (255.0 * SID_RATE_PERIODS[a_i as usize] / 985248.4) <= 0.65 * dur_2n)
                .collect();
            if let Some(&last_s) = settled_as.last() {
                a_set.insert(last_s);
                a_set.insert(last_s.saturating_sub(1).max(5));
            } else if a_cur >= 10 {
                a_set.insert(a_cur.saturating_sub(3).max(5));
                a_set.insert(a_cur.saturating_sub(4).max(5));
            }
        }
        let mut v: Vec<u8> = a_set.into_iter().collect();
        v.sort_by(|a, b| b.cmp(a));
        v
    };

    let (gt_hr, gt_nohr) = compute_physical_gatetimers(ms);

    let orig_len = (genome.wt_len as usize).min(16);
    let orig_wt: Vec<(u8, u8)> = (0..orig_len)
        .map(|i| (genome.wt_wave[i], genome.wt_note[i]))
        .collect();
    let mut wt_variants: Vec<Vec<(u8, u8)>> = Vec::new();
    if !orig_wt.is_empty() {
        wt_variants.push(orig_wt.clone());
        if orig_wt.len() >= 2 && orig_wt[0].0 == 0x81 {
            let mut start = 1usize;
            while orig_wt.len() - start >= 2 && orig_wt[start].0 <= 0x0F {
                start += 1;
            }
            if start < orig_wt.len() {
                wt_variants.push(orig_wt[start..].to_vec());
            }
        }
        if orig_wt.len() >= 2 && orig_wt[0].0 != orig_wt[orig_wt.len() - 1].0 {
            let pure_sust = vec![orig_wt[orig_wt.len() - 1]];
            if !wt_variants.contains(&pure_sust) {
                wt_variants.push(pure_sust);
            }
        }
    } else {
        wt_variants.push(vec![(0x41, 0x00)]);
    }

    let sample_arr = [*sample];
    let ref_feat_arr = [ref_feat];
    let mut cand_genomes: Vec<SidGenome> = Vec::new();
    let mut seen_cands: HashSet<GenomeCacheKey> = HashSet::new();

    for wt_v in &wt_variants {
        for &a_c in &a_cands {
            let s_cands: Vec<u8> = if a_cur >= 9 && a_c < a_cur {
                let mut s_set = vec![s_cur, (s_cur + 4).clamp(8, 15), 14u8];
                s_set.sort();
                s_set.dedup();
                s_set
            } else {
                vec![s_cur]
            };
            for &s_c in &s_cands {
                let mut onset_cands: Vec<(u8, u8, u8, u8)> = vec![
                    (gt_hr, 0xFF, d_cur, r_cur),
                    (gt_nohr, 0xFF, d_cur, r_cur),
                    (gt_hr, 0x09, d_cur, r_cur),
                ];
                let ad_orig = (a_c << 4) | d_cur;
                let sr_orig = (s_c << 4) | r_cur;
                if is_nohr_lfsr_safe(ad_orig, sr_orig) {
                    onset_cands.push((0x81, 0xFF, d_cur, r_cur));
                } else {
                    let r_safe = r_cur.min(a_c);
                    let d_safe = d_cur.min(r_safe);
                    onset_cands.push((0x81, 0xFF, d_safe, r_safe));
                    onset_cands.push((gt_nohr, 0xFF, d_safe, r_safe));
                }
                let mut seen_onsets = HashSet::new();
                for (gt_c, fw_c, d_c, r_c) in onset_cands {
                    if !seen_onsets.insert((gt_c, fw_c, d_c, r_c)) {
                        continue;
                    }
                    let mut cand_g = *genome;
                    set_wt_rows(&mut cand_g, wt_v);
                    if genome.wt_loop >= 0 && (genome.wt_loop as usize) < (cand_g.wt_len as usize) {
                        cand_g.wt_loop = genome.wt_loop;
                    }
                    cand_g.ad = (a_c << 4) | d_c;
                    cand_g.sr = (s_c << 4) | r_c;
                    cand_g.gatetimer = gt_c;
                    cand_g.firstwave = fw_c;
                    if seen_cands.insert(genome_cache_key(&cand_g, 1, ms)) {
                        cand_genomes.push(cand_g);
                    }
                }
            }
        }
    }

    if cand_genomes.is_empty() {
        return *genome;
    }

    let eval_legato_cand = |cand_g: &SidGenome, use_aa: bool, fast_f1: bool| -> f32 {
        let single_l = eval_single_genome_ms_ex(
            cand_g,
            &sample_arr,
            &ref_feat_arr,
            filter,
            1,
            ms,
            brightness,
            &renderer,
            use_aa,
            fast_f1,
        );
        let dry_3n = renderer.synthesize_channel_sequence_dry(
            &[
                (0.0, dur_2n, cand_g, p1, dyn_2n),
                (dur_2n, dur_2n, cand_g, p2, dyn_2n),
                (2.0 * dur_2n, dur_2n, cand_g, p1, dyn_2n),
            ],
            total_3n,
        );
        let n_fr_3n = (dry_3n.len() / renderer.samples_per_frame).max(6);
        let wav_3n = renderer.apply_filter_to_dry_ex(
            &dry_3n,
            n_fr_3n,
            false,
            filter,
            cand_g.role_ch,
            false,
            use_aa,
            p1,
        );
        let (c_dip, c_n2el, c_jump, c_hf, c_burst, c_dc, c_n2n1, c_n3n1) =
            compute_2note_boundary_stats(&wav_3n, sr, dur_2n, Some(p2), Some(&dry_3n));
        let c_n3n2 = c_n3n1 / c_n2n1.max(1e-4);

        let reattack_pen = 2.0 * (ref_jump - c_jump - 0.15).max(0.0).powi(2);
        let hf_crack_pen = 3.0 * (c_hf - ref_hf - 0.15).max(0.0).powi(2);
        let burst_click_pen = 3.0 * (c_burst - ref_burst - 0.15).max(0.0).powi(2);
        let dc_click_pen = 6.0 * (c_dc - ref_dc - 0.08).max(0.0).powi(2);
        let max_lvl_dev = (c_n2n1 - ref_n2n1).abs().max((c_n3n1 - ref_n3n1).abs());
        let step23_dev = (c_n3n2 - ref_n3n2).abs();
        let runaway_pen = 5.0 * (max_lvl_dev - 0.10).max(0.0).powi(2)
            + 3.0 * (step23_dev - 0.08).max(0.0).powi(2);
        let hole_pen = 1.5 * (ref_dip - c_dip - 0.08).max(0.0).powi(2)
            + 1.0 * (ref_n2el - c_n2el - 0.15).max(0.0).powi(2)
            + reattack_pen
            + hf_crack_pen
            + burst_click_pen
            + dc_click_pen
            + runaway_pen;

        single_l + hole_pen
    };

    let full_aa = renderer.sr >= 44100;
    let screen_aa = cand_genomes.len() <= 8 && full_aa;
    let screen_fast = cand_genomes.len() > 8;
    let mut scored: Vec<(f32, usize, SidGenome)> = cand_genomes
        .par_iter()
        .enumerate()
        .map(|(idx, &cand_g)| (eval_legato_cand(&cand_g, screen_aa, screen_fast), idx, cand_g))
        .collect();
    scored.sort_by(|a, b| a.0.total_cmp(&b.0).then_with(|| a.1.cmp(&b.1)));

    if screen_fast {
        let top4: Vec<(usize, SidGenome)> = scored.iter().take(4).map(|&(_, idx, g)| (idx, g)).collect();
        let mut verified: Vec<(f32, usize, SidGenome)> = top4
            .par_iter()
            .map(|&(idx, cand_g)| (eval_legato_cand(&cand_g, full_aa, false), idx, cand_g))
            .collect();
        verified.sort_by(|a, b| a.0.total_cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
        return verified.first().map_or(*genome, |x| x.2);
    }

    scored.first().map_or(*genome, |x| x.2)
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn optimize_instrument_sa_with_48k_polish(
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    seed_g: &SidGenome,
    f_opt: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
) -> (f32, f32, SidGenome) {
    if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
        let (half_sr, ref_feats_half) =
            prepare_half_rate_refs(trimmed_refs, samp_slice, sample_rate);
        let aa_decim = search_opts.enable_aa_decimation != 0;

        let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581, multispeed);
        let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);

        let init_loss_full = eval_single_genome_ms_ex(
            seed_g,
            samp_slice,
            ref_feats_full,
            f_opt,
            voices_mode,
            multispeed,
            brightness,
            &renderer_full,
            aa_decim,
            false,
        );

        let (_init_half, _best_half, _best_g_half, top_cands) = optimize_instrument_sa_top_k(
            samp_slice,
            &ref_feats_half,
            seed_g,
            f_opt,
            iterations,
            task_seed,
            voices_mode,
            multispeed,
            brightness,
            &renderer_half,
            search_opts,
            6,
        );

        let eval_top = |(idx, &cand): (usize, &SidGenome)| {
            let l = eval_single_genome_ms_ex(
                &cand,
                samp_slice,
                ref_feats_full,
                f_opt,
                voices_mode,
                multispeed,
                brightness,
                &renderer_full,
                aa_decim,
                false,
            );
            (l, idx, cand)
        };
        let scored_full: Vec<(f32, usize, SidGenome)> =
            if should_use_rayon(search_opts.max_inner_threads) {
                top_cands.par_iter().enumerate().map(eval_top).collect()
            } else {
                top_cands.iter().enumerate().map(eval_top).collect()
            };

        let mut best_full_loss = if init_loss_full.is_finite() && init_loss_full >= 0.0 {
            init_loss_full
        } else {
            f32::INFINITY
        };
        let mut best_full_genome = *seed_g;
        for (l, _idx, cand) in scored_full {
            if l.is_finite() && l >= 0.0 && l < best_full_loss {
                best_full_loss = l;
                best_full_genome = cand;
            }
        }

        let (polished_l, polished_g) = if search_opts.enable_coord_polish != 0 {
            focused_48k_coord_polish(
                best_full_genome,
                best_full_loss,
                samp_slice,
                ref_feats_full,
                f_opt,
                voices_mode,
                multispeed,
                brightness,
                &renderer_full,
                search_opts,
            )
        } else {
            (best_full_loss, best_full_genome)
        };
        (init_loss_full, polished_l, polished_g)
    } else {
        let renderer = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
        optimize_instrument_sa_ex(
            samp_slice,
            ref_feats_full,
            seed_g,
            f_opt,
            iterations,
            task_seed,
            voices_mode,
            multispeed,
            brightness,
            &renderer,
            search_opts,
        )
    }
}

pub(crate) type MultiSeedSaPolishResult = (
    f32,
    f32,
    SidGenome,
    Option<(f32, SidGenome)>,
    Option<(f32, SidGenome)>,
);

#[allow(clippy::too_many_arguments)]
pub(crate) fn optimize_instrument_sa_multi_seed_with_48k_polish(
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    raw_seeds: &[SidGenome],
    f_opt: Option<&FilterSpec>,
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
    want_compact: bool,
) -> MultiSeedSaPolishResult {
    if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
        let (half_sr, ref_feats_half) =
            prepare_half_rate_refs(trimmed_refs, samp_slice, sample_rate);
        let aa_decim = search_opts.enable_aa_decimation != 0;
        let use_par = should_use_rayon(search_opts.max_inner_threads);

        let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581, multispeed);
        let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);

        let eval_full_ms = |g: &SidGenome| -> f32 {
            eval_single_genome_ms_ex(
                g,
                samp_slice,
                ref_feats_full,
                f_opt,
                voices_mode,
                multispeed,
                brightness,
                &renderer_full,
                aa_decim,
                false,
            )
        };

        let mut init_best_g = raw_seeds[0];
        let mut init_loss_full = f32::INFINITY;
        let init_scores: Vec<f32> = if use_par && raw_seeds.len() > 1 {
            raw_seeds.par_iter().map(eval_full_ms).collect()
        } else {
            raw_seeds.iter().map(eval_full_ms).collect()
        };
        for (&sg, sl) in raw_seeds.iter().zip(init_scores) {
            if sl.is_finite() && sl >= 0.0 && sl < init_loss_full {
                init_loss_full = sl;
                init_best_g = sg;
            }
        }

        let half_out = optimize_instrument_sa_multi_seed_ex(
            samp_slice,
            &ref_feats_half,
            raw_seeds,
            f_opt,
            iterations,
            task_seed,
            voices_mode,
            multispeed,
            brightness,
            &renderer_half,
            search_opts,
            6,
            want_compact,
        );

        let top_scores: Vec<f32> = if use_par && half_out.top_k.len() > 1 {
            half_out.top_k.par_iter().map(eval_full_ms).collect()
        } else {
            half_out.top_k.iter().map(eval_full_ms).collect()
        };
        let mut best_full_loss = if init_loss_full.is_finite() && init_loss_full >= 0.0 {
            init_loss_full
        } else {
            f32::INFINITY
        };
        let mut best_full_genome = init_best_g;
        for (&cand, l) in half_out.top_k.iter().zip(top_scores) {
            if l.is_finite() && l >= 0.0 && l < best_full_loss {
                best_full_loss = l;
                best_full_genome = cand;
            }
        }
        let (polished_l, polished_g) = if search_opts.enable_coord_polish != 0 {
            focused_48k_coord_polish(
                best_full_genome,
                best_full_loss,
                samp_slice,
                ref_feats_full,
                f_opt,
                voices_mode,
                multispeed,
                brightness,
                &renderer_full,
                search_opts,
            )
        } else {
            (best_full_loss, best_full_genome)
        };

        let polish_compact = |compact_opt: Option<(f32, SidGenome)>| -> Option<(f32, SidGenome)> {
            compact_opt.map(|(_, cg)| {
                let cl = eval_full_ms(&cg);
                if search_opts.enable_coord_polish != 0 && cg != polished_g {
                    focused_48k_coord_polish(
                        cg,
                        cl,
                        samp_slice,
                        ref_feats_full,
                        f_opt,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer_full,
                        search_opts,
                    )
                } else {
                    (cl, cg)
                }
            })
        };
        let mut c2_full = if want_compact {
            polish_compact(half_out.compact2)
        } else {
            None
        };
        let mut c4_full = if want_compact {
            polish_compact(half_out.compact4)
        } else {
            None
        };
        if want_compact {
            if (polished_g.wt_len as usize) <= 2
                && c2_full.is_none_or(|(l2, _)| polished_l <= l2)
            {
                c2_full = Some((polished_l, polished_g));
            }
            if let Some((l2, g2)) = c2_full {
                if c4_full.is_none_or(|(l4, _)| l2 <= l4) {
                    c4_full = Some((l2, g2));
                }
            }
            if (polished_g.wt_len as usize) <= 4
                && c4_full.is_none_or(|(l4, _)| polished_l <= l4)
            {
                c4_full = Some((polished_l, polished_g));
            }
        }
        (init_loss_full, polished_l, polished_g, c2_full, c4_full)
    } else {
        let renderer = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
        let out = optimize_instrument_sa_multi_seed_ex(
            samp_slice,
            ref_feats_full,
            raw_seeds,
            f_opt,
            iterations,
            task_seed,
            voices_mode,
            multispeed,
            brightness,
            &renderer,
            search_opts,
            1,
            want_compact,
        );
        (out.init_loss, out.best_loss, out.best_genome, out.compact2, out.compact4)
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn optimize_instrument_multi_seed_pairs_with_48k_polish(
    pairs: &[(SidGenome, FilterSpec)],
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    iterations: usize,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
) -> (SidGenome, FilterSpec, f32) {
    if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
        let (half_sr, ref_feats_half) =
            prepare_half_rate_refs(trimmed_refs, samp_slice, sample_rate);
        let aa_decim = search_opts.enable_aa_decimation != 0;
        let use_par = should_use_rayon(search_opts.max_inner_threads);

        let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581, multispeed);
        let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);

        let init_scores = eval_genome_filter_pairs_ms_ex(
            pairs,
            samp_slice,
            ref_feats_full,
            voices_mode,
            multispeed,
            brightness,
            &renderer_full,
            aa_decim,
            use_par,
            false,
        );
        let mut best_full_g = pairs[0].0;
        let mut best_full_f = pairs[0].1;
        let mut best_full_l = f32::INFINITY;
        for (&(sg, sf), &sl) in pairs.iter().zip(init_scores.iter()) {
            if sl.is_finite() && sl < best_full_l {
                best_full_l = sl;
                best_full_g = sg;
                best_full_f = sf;
            }
        }

        let (half_g, half_f, _half_l) = optimize_instrument_multi_seed_pairs_ex(
            pairs,
            samp_slice,
            &ref_feats_half,
            iterations,
            task_seed,
            voices_mode,
            multispeed,
            brightness,
            &renderer_half,
            search_opts,
        );
        let half_full_l = eval_single_genome_ms_ex(
            &half_g,
            samp_slice,
            ref_feats_full,
            active_filter_opt(&half_f),
            voices_mode,
            multispeed,
            brightness,
            &renderer_full,
            aa_decim,
            false,
        );
        if half_full_l.is_finite() && half_full_l < best_full_l {
            best_full_l = half_full_l;
            best_full_g = half_g;
            best_full_f = half_f;
        }

        if search_opts.enable_coord_polish != 0 {
            let (polished_l, polished_g) = coordinate_descent_polish_ex(
                best_full_g,
                best_full_l,
                samp_slice,
                ref_feats_full,
                active_filter_opt(&best_full_f),
                voices_mode,
                multispeed,
                brightness,
                &renderer_full,
                search_opts,
                aa_decim,
            );
            (polished_g, best_full_f, polished_l)
        } else {
            (best_full_g, best_full_f, best_full_l)
        }
    } else {
        let renderer = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
        optimize_instrument_multi_seed_pairs_ex(
            pairs,
            samp_slice,
            ref_feats_full,
            iterations,
            task_seed,
            voices_mode,
            multispeed,
            brightness,
            &renderer,
            search_opts,
        )
    }
}

// ============================================================================
