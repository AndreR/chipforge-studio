mod engine;
mod scope;
#[cfg(test)]
mod tests;
mod tracker_player;

pub use engine::*;
pub use scope::*;
pub use tracker_player::*;

#[cfg(test)]
pub(crate) static AUDIO_TEST_LOCK: once_cell::sync::Lazy<std::sync::Mutex<()>> =
    once_cell::sync::Lazy::new(|| std::sync::Mutex::new(()));

#[cfg(test)]
pub(crate) struct AudioTestGuard {
    _lock: std::sync::MutexGuard<'static, ()>,
}

#[cfg(test)]
impl AudioTestGuard {
    pub(crate) fn new(stream_started: bool) -> Self {
        let lock = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        stop_audio();
        set_vice_stereo_mode(0);
        if stream_started {
            PLAYER.stream_started.store(true, std::sync::atomic::Ordering::SeqCst);
        }
        Self { _lock: lock }
    }
}

#[cfg(test)]
impl Drop for AudioTestGuard {
    fn drop(&mut self) {
        set_vice_stereo_mode(0);
        stop_audio();
    }
}
