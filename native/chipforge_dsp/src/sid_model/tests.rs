use super::*;

    #[test]
    fn filter_mask_zero_preserved_in_compute_and_apply_resid_fp() {
        for is_6581 in [false, true] {
            let renderer = FastGt2SidRenderer::new(44100, is_6581, 1);
            let mut g = SidGenome::default();
            g.firstwave = 0x21;
            g.wt_len = 1;
            g.wt_wave[0] = 0x21;
            g.wt_note[0] = 0x00;

            let (dry, n_frames, has_t0, _) =
                renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                    &g, 60, 0.25, 1.0, 1, false, 0.0, false, None, None,
                );
            let unfiltered = renderer.apply_filter_to_dry_ex(
                &dry, n_frames, has_t0, None, 0, false, false, 60,
            );

            // 1. FTBL with explicit 0x0 voice mask even when filt_voice_mask is non-zero (0x01)
            // Use HP mode (0xC0) at high cutoff (0xF0) so filtering strongly attenuates the 261 Hz sawtooth.
            let mut fs_ftbl_zero = FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: 0xF0,
                filt_res: 0x08,
                filt_voice_mask: 0x01,
                ft_len: 2,
                ft_loop: -1,
                ..Default::default()
            };
            fs_ftbl_zero.ft_l[0] = 0xC0;
            fs_ftbl_zero.ft_r[0] = 0x80; // res=8, mask=0x00
            fs_ftbl_zero.ft_l[1] = 0x00;
            fs_ftbl_zero.ft_r[1] = 0xF0;

            let (_, _, fmodes) = renderer.compute_filter_frames_raw(Some(&fs_ftbl_zero), 4, 60);
            assert!(
                fmodes.iter().all(|&m| (m & 0x0F) == 0x00),
                "compute_filter_frames_raw must preserve ft_r & 0x0F == 0, got {fmodes:?}"
            );

            let masked_zero = renderer.apply_filter_to_dry_ex(
                &dry, n_frames, has_t0, Some(&fs_ftbl_zero), 0, false, false, 60,
            );
            if !is_6581 {
                let max_diff_ftbl: f32 = unfiltered
                    .iter()
                    .zip(masked_zero.iter())
                    .map(|(a, b)| (a - b).abs())
                    .fold(0.0f32, f32::max);
                assert!(
                    max_diff_ftbl < 1e-4,
                    "8580 FTBL mask 0x00 must match unfiltered (max_diff={max_diff_ftbl})"
                );
            } else {
                // On 6581, mode=HP with mask=0x00 still models intermixing_leaks from vf,
                // but does NOT high-pass attenuate the voice (unlike mask=0x01 at cutoff 0xF0).
                let mut fs_ftbl_one = fs_ftbl_zero;
                fs_ftbl_one.ft_r[0] = 0x81; // res=8, mask=0x01
                let masked_one = renderer.apply_filter_to_dry_ex(
                    &dry, n_frames, has_t0, Some(&fs_ftbl_one), 0, false, false, 60,
                );
                let rms = |buf: &[f32]| -> f32 {
                    (buf.iter().map(|&x| x * x).sum::<f32>() / buf.len().max(1) as f32).sqrt()
                };
                let rms_unfilt = rms(&unfiltered);
                let rms_zero = rms(&masked_zero);
                let rms_one = rms(&masked_one);
                assert!(
                    (rms_zero - rms_unfilt).abs() < 0.05 && rms_zero > rms_one * 1.5,
                    "6581 FTBL mask 0x00 must bypass HP cutoff (unfilt={rms_unfilt:.4}, zero={rms_zero:.4}, filtered={rms_one:.4})"
                );
            }

            // 2. Static filt_voice_mask == 0x00 must also preserve 0x00 in compute_filter_frames_raw
            let fs_static_zero = FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: 0x10,
                filt_res: 0x08,
                filt_voice_mask: 0x00,
                ..Default::default()
            };
            let (_, _, static_fmodes) = renderer.compute_filter_frames_raw(Some(&fs_static_zero), 4, 60);
            assert!(
                static_fmodes.iter().all(|&m| (m & 0x0F) == 0x00),
                "compute_filter_frames_raw must preserve filt_voice_mask == 0, got {static_fmodes:?}"
            );
        }
    }

    #[test]
    fn pt_len_nonzero_runs_pulse_exec_and_init_pw_in_frames_and_sequence() {
        let renderer = FastGt2SidRenderer::new(44100, false, 1);
        let mut g = SidGenome {
            ad: 0x00,
            sr: 0xF0,
            firstwave: 0x09,
            pt_init: 0x0700,
            wt_len: 2,
            wt_loop: -1,
            pt_len: 3,
            pt_loop: 1,
            ..Default::default()
        };
        // WTBL starts on triangle, then switches to pulse via $F7 0x41
        g.wt_wave[0] = 0x11;
        g.wt_note[0] = 0x00;
        g.wt_wave[1] = 0xF7;
        g.wt_note[1] = 0x41;
        // PTBL: row 0 sets 0x0240 (1 frame), row 1 ramps +0x20 for 2 ticks
        g.pt_l[0] = 0x82;
        g.pt_r[0] = 0x40;
        g.pt_l[1] = 0x02;
        g.pt_r[1] = 0x20;
        g.pt_l[2] = 0x02;
        g.pt_r[2] = 0xE0;

        let vf = renderer.build_voice_frames_ex(&g, 60, 0.30, 1.0, 1, false, None, None, 0.0);
        assert_eq!(vf.frame_pw[0], 0x0240, "build_voice_frames_ex must initialize PW from pt_l[0]/pt_r[0]");
        assert_eq!(vf.frame_pw[1], 0x0240, "frame 1 executes PTBL row 0 (0x82 0x40)");
        assert_eq!(vf.frame_pw[2], 0x0260, "frame 2 must step PTBL row 1 (+0x20) when pt_len > 0");
        assert_eq!(vf.frame_pw[3], 0x0280);

        // synthesize_channel_sequence_dry must also initialize from pt_l[0]/pt_r[0] and step PTBL
        // (verified by comparing against identical genome with static pt_init=0x0700 & pt_len=0)
        let mut g_static = g;
        g_static.pt_len = 0;
        let seq_pt = renderer.synthesize_channel_sequence_dry(&[(0.0, 0.25, &g, 60, 1.0)], 0.30);
        let seq_static = renderer.synthesize_channel_sequence_dry(&[(0.0, 0.25, &g_static, 60, 1.0)], 0.30);
        let diff_rms = (seq_pt
            .iter()
            .zip(seq_static.iter())
            .map(|(a, b)| (a - b) * (a - b))
            .sum::<f32>()
            / seq_pt.len() as f32)
            .sqrt();
        assert!(
            diff_rms > 0.01,
            "sequence dry render with pt_len > 0 must use PTBL PW instead of static pt_init (diff_rms={diff_rms})"
        );
    }

    #[test]
    fn vibrato_check_requires_valid_cmp_and_shift_when_has_vib_zero() {
        let renderer = FastGt2SidRenderer::new(44100, false, 1);
        let mut g = SidGenome {
            firstwave: 0x41,
            has_vib: 0,
            vibdelay: 2,
            vib_cmp: 0,
            vib_shift: 0,
            wt_len: 1,
            ..Default::default()
        };
        g.wt_wave[0] = 0x41;
        g.wt_note[0] = 0x00;

        let vf = renderer.build_voice_frames_ex(&g, 60, 0.30, 1.0, 1, false, None, None, 0.0);
        let f0 = vf.frame_freq[0];
        assert!(
            vf.frame_freq.iter().all(|&f| f == f0),
            "leftover vibdelay with has_vib=0 and zero vib_cmp/vib_shift must not modulate pitch"
        );
    }

    #[test]
    fn sequence_render_respects_per_voice_ftbl_mask() {
        let mut g = SidGenome::default();
        g.role_ch = 0; // voice_bit = 0x01
        g.firstwave = 0x21;
        g.wt_len = 1;
        g.wt_wave[0] = 0x21;
        g.wt_note[0] = 0x00;

        let mut fs_other_voice = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0xF0,
            filt_res: 0x08,
            filt_voice_mask: 0x01,
            ft_len: 2,
            ft_loop: -1,
            ..Default::default()
        };
        fs_other_voice.ft_l[0] = 0xC0;
        fs_other_voice.ft_r[0] = 0x82; // res=8, mask=0x02 (voice 2 only, NOT role_ch 0)
        fs_other_voice.ft_l[1] = 0x00;
        fs_other_voice.ft_r[1] = 0xF0;

        let mut fs_this_voice = fs_other_voice;
        fs_this_voice.ft_r[0] = 0x81; // res=8, mask=0x01 (voice 1)

        let tier = SidSequenceTier {
            layer_offset: 0,
            layer_count: 1,
            voices_per_chip: 1,
            target_chip: 0,
            is_same_chip: 1,
            _pad: 0,
        };
        let note = SidSequenceNote {
            start_sec: 0.0,
            gate_sec: 0.25,
            midi_pitch: 60,
            velocity_dyn: 1.0,
            channel: 0,
            tier_index: 0,
        };
        let render = |f: FilterSpec| {
            let layer = SequenceLayerSpec {
                genome: g,
                filter: f,
                detune_cents: 0.0,
                vol: 15,
            };
            render_sidfont_sequence_stereo_with_voices(
                &[tier], &[layer], &[note], 0.30, false, 1, false, 44100,
            )
            .0
        };

        let wav_unfilt = render(FilterSpec::default());
        let wav_other = render(fs_other_voice);
        let wav_this = render(fs_this_voice);

        let max_diff_unfilt = wav_unfilt
            .iter()
            .zip(wav_other.iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0.0f32, f32::max);
        let max_diff_filt = wav_this
            .iter()
            .zip(wav_other.iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0.0f32, f32::max);

        assert!(
            max_diff_unfilt < 1e-4,
            "sequence render with FTBL mask 0x02 for role_ch 0 must bypass filter (diff={max_diff_unfilt})"
        );
        assert!(
            max_diff_filt > 0.05,
            "sequence render with FTBL mask 0x02 must differ from active HP mask 0x01 (diff={max_diff_filt})"
        );
    }
