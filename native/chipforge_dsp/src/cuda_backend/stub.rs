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

    pub fn has_gpu_feature_extraction(&self) -> bool {
        false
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
    pub fn render_fused_batch_with_peaks_ex(
        &self,
        _jobs: &[GpuNoteJob],
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>), String> {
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
    ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_features_batch_ex(
        &self,
        _jobs: &[GpuNoteJob],
        _midi_pitches: &[i32],
        _gate_secs: &[Option<f64>],
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_features_batch_with_flags(
        &self,
        _jobs: &[GpuNoteJob],
        _midi_pitches: &[i32],
        _gate_secs: &[Option<f64>],
        _patch_flags: Option<&[u32]>,
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_grid_features_batch_ex(
        &self,
        _dry_wav: &[f32],
        _n_frames: usize,
        _samples_per_frame: usize,
        _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        _n_out_samples: usize,
        _sample_rate: u32,
        _midi_pitch: i32,
        _gate_sec: Option<f64>,
        _env_peak: f32,
        _is_6581: bool,
        _aa_decimation: bool,
        _trim_test_f0: bool,
        _peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_multi_dry_filter_grid_features_batch_ex(
        &self,
        _dry_wavs: &[&[f32]],
        _dry_indices: &[i32],
        _env_peaks: &[f32],
        _trim_f0_per_job: &[bool],
        _midi_pitches: &[i32],
        _gate_secs: &[Option<f64>],
        _n_frames: usize,
        _samples_per_frame: usize,
        _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_multi_dry_filter_grid_features_batch_with_flags(
        &self,
        _dry_wavs: &[&[f32]],
        _dry_indices: &[i32],
        _env_peaks: &[f32],
        _trim_f0_per_job: &[bool],
        _midi_pitches: &[i32],
        _gate_secs: &[Option<f64>],
        _patch_flags: Option<&[u32]>,
        _n_frames: usize,
        _samples_per_frame: usize,
        _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    pub fn has_concurrent_callers(&self) -> bool {
        false
    }

    pub fn has_cross_sid_mix_gpu(&self) -> bool {
        false
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_cross_sid_layer_mix_features_ex(
        &self,
        _layer_jobs: &[GpuNoteJob],
        _fixed_wavs: &[&[f32]],
        _fixed_peaks: &[f32],
        _fixed_raw_peaks: &[f32],
        _mixes: &[CrossSidMixSpec],
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_cross_sid_layer_mix_features_with_flags(
        &self,
        _layer_jobs: &[GpuNoteJob],
        _fixed_wavs: &[&[f32]],
        _fixed_peaks: &[f32],
        _fixed_raw_peaks: &[f32],
        _mixes: &[CrossSidMixSpec],
        _patch_flags: Option<&[u32]>,
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    pub fn microbatch_stats(&self) -> (u64, u64) {
        (0, 0)
    }

    pub fn submit_fused_features_microbatch(
        &self,
        _jobs: Vec<GpuNoteJob>,
        _midi_pitches: Vec<i32>,
        _gate_secs: Vec<Option<f64>>,
        _meta: MicroBatchMeta,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    pub fn submit_fused_features_microbatch_with_flags(
        &self,
        _jobs: Vec<GpuNoteJob>,
        _midi_pitches: Vec<i32>,
        _gate_secs: Vec<Option<f64>>,
        _patch_flags: Option<Vec<u32>>,
        _meta: MicroBatchMeta,
    ) -> Result<Vec<AudioFeatures>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    pub fn submit_fused_waveforms_microbatch(
        &self,
        _jobs: Vec<GpuNoteJob>,
        _meta: MicroBatchMeta,
    ) -> Result<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>), String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    pub fn has_gpu_loss_eval(&self) -> bool {
        false
    }

    pub fn has_shared_filter_gpu(&self) -> bool {
        false
    }

    pub fn release_idle_vram(&self) {}

    pub fn upload_ref_features(&self, _ref_feats: &[AudioFeatures]) -> Result<RefFeaturesHandle, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn submit_fused_losses_microbatch(
        &self,
        _jobs: Vec<GpuNoteJob>,
        _ref_handle: &RefFeaturesHandle,
        _genomes: Vec<SidGenome>,
        _midi_pitches: Vec<i32>,
        _gate_secs: Vec<Option<f64>>,
        _sample_dyns: Vec<f32>,
        _patch_flags: Option<Vec<u32>>,
        _brightness: f32,
        _multispeed: u8,
        _include_fine_am: bool,
        _fast_f1_loss: bool,
        _meta: MicroBatchMeta,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_losses_batch_ex(
        &self,
        _jobs: &[GpuNoteJob],
        _ref_handle: &RefFeaturesHandle,
        _genomes: &[SidGenome],
        _midi_pitches: &[i32],
        _gate_secs: &[Option<f64>],
        _sample_dyns: &[f32],
        _patch_flags: Option<&[u32]>,
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
        _brightness: f32,
        _multispeed: u8,
        _include_fine_am: bool,
        _fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_multi_dry_filter_grid_losses_batch_ex(
        &self,
        _dry_wavs: &[&[f32]],
        _dry_indices: &[i32],
        _env_peaks: &[f32],
        _trim_f0_per_job: &[bool],
        _midi_pitches: &[i32],
        _gate_secs: &[Option<f64>],
        _ref_handle: &RefFeaturesHandle,
        _genomes: &[SidGenome],
        _sample_dyns: &[f32],
        _patch_flags: Option<&[u32]>,
        _n_frames: usize,
        _samples_per_frame: usize,
        _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
        _brightness: f32,
        _multispeed: u8,
        _include_fine_am: bool,
        _fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_cross_sid_layer_mix_losses_ex(
        &self,
        _layer_jobs: &[GpuNoteJob],
        _fixed_wavs: &[&[f32]],
        _fixed_peaks: &[f32],
        _fixed_raw_peaks: &[f32],
        _mixes: &[CrossSidMixSpec],
        _ref_handle: &RefFeaturesHandle,
        _genomes: &[SidGenome],
        _sample_dyns: &[f32],
        _patch_flags: Option<&[u32]>,
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
        _brightness: f32,
        _multispeed: u8,
        _include_fine_am: bool,
        _fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_dry_batch_to_vram(
        &self,
        _jobs: &[GpuNoteJob],
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
    ) -> Result<VramDryBuffer, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_shared_filter_batch_ex(
        &self,
        _dry_v1: &VramDryBuffer,
        _dry_v2: &VramDryBuffer,
        _dry_v3: Option<&VramDryBuffer>,
        _shared_jobs: &[SharedFilterJob],
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<Vec<f32>>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_shared_filter_losses_batch(
        &self,
        _dry_v1: &VramDryBuffer,
        _dry_v2: &VramDryBuffer,
        _dry_v3: Option<&VramDryBuffer>,
        _shared_jobs: &[SharedFilterJob],
        _ref_handle: &RefFeaturesHandle,
        _genomes: &[SidGenome],
        _sample_dyns: &[f32],
        _patch_flags: Option<&[u32]>,
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
        _brightness: f32,
        _multispeed: u8,
        _include_fine_am: bool,
        _fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    pub fn has_stft_bank_gpu(&self) -> bool {
        false
    }

    pub fn has_analytic_filter_gpu(&self) -> bool {
        false
    }

    pub fn has_drum_loss_gpu(&self) -> bool {
        false
    }

    pub fn extract_stft_bank_from_vram(
        &self,
        _dry_wavs: &VramDryBuffer,
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
    ) -> Result<VramStftBank, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_jobs_to_stft_bank(
        &self,
        _jobs: &[GpuNoteJob],
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<VramStftBank, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fixed_wavs_to_stft_bank(
        &self,
        _fixed_wavs: &[&[f32]],
        _fixed_peaks: &[f32],
        _fixed_raw_peaks: &[f32],
        _n_out_samples: usize,
        _sample_rate: u32,
    ) -> Result<VramStftBank, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn eval_stft_mix_losses_batch(
        &self,
        _lib_bank: &VramStftBank,
        _fixed_bank: &VramStftBank,
        _mixes: &[CrossSidMixSpec],
        _ref_handle: &RefFeaturesHandle,
        _genomes: &[SidGenome],
        _sample_dyns: &[f32],
        _brightness: f32,
        _multispeed: u8,
        _fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn eval_analytic_8580_filter_grid_losses(
        &self,
        _dry_bank: &VramStftBank,
        _dry_indices: &[i32],
        _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        _midi_pitches: &[i32],
        _gate_secs: &[Option<f64>],
        _ref_handle: &RefFeaturesHandle,
        _genomes: &[SidGenome],
        _sample_dyns: &[f32],
        _n_frames: usize,
        _peak_norm: bool,
        _brightness: f32,
        _multispeed: u8,
        _fast_f1_loss: bool,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    pub fn upload_drum_ref_features(
        &self,
        _ref_feats: &[DrumAudioFeatures],
        _sample_rate: u32,
        _n_out_samples: usize,
    ) -> Result<RefDrumHandle, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_fused_drum_losses_batch_ex(
        &self,
        _jobs: &[GpuNoteJob],
        _ref_handle: &RefDrumHandle,
        _genomes: &[SidGenome],
        _n_frames: usize,
        _samples_per_frame: usize,
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_multi_dry_drum_filter_grid_losses_ex(
        &self,
        _dry_wavs: &[&[f32]],
        _dry_indices: &[i32],
        _trim_f0_per_job: &[bool],
        _ref_handle: &RefDrumHandle,
        _genomes: &[SidGenome],
        _n_frames: usize,
        _samples_per_frame: usize,
        _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
        _n_out_samples: usize,
        _sample_rate: u32,
        _is_6581: bool,
        _aa_decimation: bool,
        _peak_norm: bool,
    ) -> Result<Vec<f32>, String> {
        Err("CUDA backend is only available on Windows".to_string())
    }
}
