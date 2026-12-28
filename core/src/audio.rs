use crate::models::{AccountSession, AudioStreamCandidate, PlaybackSnapshot};
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::{SampleFormat, Stream, StreamConfig};
use reqwest::Client;
use std::collections::VecDeque;
use std::io::Cursor;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::mpsc::{self, Sender};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::time::Duration;
use symphonia::core::audio::{AudioBufferRef, SampleBuffer, SignalSpec};
use symphonia::core::codecs::{DecoderOptions, CODEC_TYPE_AAC, CODEC_TYPE_NULL};
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::{FormatOptions, SeekMode, SeekTo};
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;
use symphonia::core::units::Time;

const MAX_PRELOAD_BYTES: usize = 10 * 1024 * 1024; // 10 MB volatile RAM cap per preloaded track
const MAX_DOWNLOAD_BYTES: usize = 80 * 1024 * 1024;
const NO_PENDING_SEEK: u64 = u64::MAX;

pub struct PreloadedAudio {
    pub video_id: String,
    pub quality: String,
    pub bytes: Vec<u8>,
    pub bitrate_kbps: u32,
    pub itag: u32,
    pub duration_secs: f64,
}

/// Bounded streaming PCM ring buffer (~2-3 seconds max = ~1.1 MB at 48kHz stereo f32)
/// instead of decoding an entire 4-10 minute song (~90-250 MB) into RAM!
struct PcmBuffer {
    ring: VecDeque<f32>,
    decode_finished: bool,
    had_audio: bool,
}

#[derive(Clone, Debug)]
struct MetaStatus {
    status: String,
    bitrate_kbps: u32,
    error: Option<String>,
}

enum StreamCmd {
    EnsureReady(mpsc::Sender<Result<u32, String>>),
    Start(mpsc::Sender<Result<u32, String>>),
    Pause,
    Drop,
}

/// Owns the Windows WASAPI `cpal::Stream` strictly on a single dedicated OS thread
/// so COM apartment affinity is never violated and no `unsafe impl Send` is needed.
/// The OS thread is spawned lazily on first playback (0 background audio threads while idle!).
#[derive(Clone)]
struct StreamController {
    tx: Arc<OnceLock<Sender<StreamCmd>>>,
    pcm: Arc<Mutex<PcmBuffer>>,
    played_frames: Arc<AtomicU64>,
    is_playing: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
    stream_broken: Arc<AtomicBool>,
    output_sample_rate: Arc<AtomicU32>,
}

impl StreamController {
    fn new(
        pcm: Arc<Mutex<PcmBuffer>>,
        played_frames: Arc<AtomicU64>,
        is_playing: Arc<AtomicBool>,
        track_ended: Arc<AtomicBool>,
        volume_bits: Arc<AtomicU32>,
        output_sample_rate: Arc<AtomicU32>,
    ) -> Self {
        Self {
            tx: Arc::new(OnceLock::new()),
            pcm,
            played_frames,
            is_playing,
            track_ended,
            volume_bits,
            stream_broken: Arc::new(AtomicBool::new(false)),
            output_sample_rate,
        }
    }

    fn sender(&self) -> &Sender<StreamCmd> {
        self.tx.get_or_init(|| {
            let (tx, rx) = mpsc::channel::<StreamCmd>();
            let pcm = self.pcm.clone();
            let played_frames = self.played_frames.clone();
            let is_playing = self.is_playing.clone();
            let track_ended = self.track_ended.clone();
            let volume_bits = self.volume_bits.clone();
            let broken_c = self.stream_broken.clone();
            let rate_c = self.output_sample_rate.clone();

            let _ = std::thread::Builder::new()
                .name("sonor-wasapi-ctrl".into())
                .spawn(move || {
                    let mut stream: Option<Stream> = None;
                    while let Ok(cmd) = rx.recv() {
                        match cmd {
                            StreamCmd::EnsureReady(reply) => {
                                if stream.is_some() && !broken_c.load(Ordering::Acquire) {
                                    let _ = reply.send(Ok(rate_c.load(Ordering::Relaxed)));
                                    continue;
                                }
                                if let Some(old) = stream.take() {
                                    let _ = old.pause();
                                    drop(old);
                                }
                                broken_c.store(false, Ordering::Release);
                                match init_cpal_stream(
                                    pcm.clone(),
                                    played_frames.clone(),
                                    is_playing.clone(),
                                    track_ended.clone(),
                                    volume_bits.clone(),
                                    broken_c.clone(),
                                ) {
                                    Ok((s, sr)) => {
                                        rate_c.store(sr, Ordering::Relaxed);
                                        stream = Some(s);
                                        let _ = reply.send(Ok(sr));
                                    }
                                    Err(e) => {
                                        let _ = reply.send(Err(e));
                                    }
                                }
                            }
                            StreamCmd::Start(reply) => {
                                let needs_rebuild = broken_c.swap(false, Ordering::AcqRel)
                                    || match stream.as_ref() {
                                        Some(s) => s.play().is_err(),
                                        None => true,
                                    };
                                if !needs_rebuild {
                                    let _ = reply.send(Ok(rate_c.load(Ordering::Relaxed)));
                                    continue;
                                }
                                if let Some(old) = stream.take() {
                                    let _ = old.pause();
                                    drop(old);
                                }
                                match init_cpal_stream(
                                    pcm.clone(),
                                    played_frames.clone(),
                                    is_playing.clone(),
                                    track_ended.clone(),
                                    volume_bits.clone(),
                                    broken_c.clone(),
                                ) {
                                    Ok((s, sr)) => {
                                        rate_c.store(sr, Ordering::Relaxed);
                                        if let Err(e) = s.play() {
                                            let _ =
                                                reply.send(Err(format!("Audio start error: {e}")));
                                        } else {
                                            stream = Some(s);
                                            let _ = reply.send(Ok(sr));
                                        }
                                    }
                                    Err(e) => {
                                        let _ = reply.send(Err(e));
                                    }
                                }
                            }
                            StreamCmd::Pause => {
                                if let Some(ref s) = stream {
                                    let _ = s.pause();
                                }
                            }
                            StreamCmd::Drop => {
                                if let Some(old) = stream.take() {
                                    let _ = old.pause();
                                    drop(old);
                                }
                                broken_c.store(false, Ordering::Release);
                            }
                        }
                    }
                    if let Some(old) = stream.take() {
                        let _ = old.pause();
                        drop(old);
                    }
                });

            tx
        })
    }

    fn ensure_ready(&self) -> Result<u32, String> {
        let (reply_tx, reply_rx) = mpsc::channel();
        self.sender()
            .send(StreamCmd::EnsureReady(reply_tx))
            .map_err(|_| "Audio controller thread stopped".to_string())?;
        reply_rx
            .recv_timeout(Duration::from_secs(5))
            .map_err(|_| "Timed out waiting for audio output device".to_string())?
    }

    fn start(&self) -> Result<u32, String> {
        let (reply_tx, reply_rx) = mpsc::channel();
        self.sender()
            .send(StreamCmd::Start(reply_tx))
            .map_err(|_| "Audio controller thread stopped".to_string())?;
        reply_rx
            .recv_timeout(Duration::from_secs(5))
            .map_err(|_| "Timed out starting audio output device".to_string())?
    }

    fn pause(&self) {
        if let Some(tx) = self.tx.get() {
            let _ = tx.send(StreamCmd::Pause);
        }
    }

    fn drop_stream(&self) {
        if let Some(tx) = self.tx.get() {
            let _ = tx.send(StreamCmd::Drop);
        }
    }

    fn is_broken(&self) -> bool {
        self.stream_broken.load(Ordering::Acquire)
    }

    fn current_rate(&self) -> u32 {
        self.output_sample_rate.load(Ordering::Relaxed).max(1)
    }
}

#[derive(Clone)]
pub struct AudioEngine {
    playback_task: Arc<Mutex<Option<tokio::task::AbortHandle>>>,
    preload_task: Arc<Mutex<Option<tokio::task::AbortHandle>>>,
    pcm: Arc<Mutex<PcmBuffer>>,
    played_frames: Arc<AtomicU64>,
    meta: Arc<Mutex<MetaStatus>>,
    preload: Arc<Mutex<Option<PreloadedAudio>>>,
    preload_gen: Arc<AtomicU64>,
    is_playing: Arc<AtomicBool>,
    user_paused: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
    generation: Arc<AtomicU64>,
    duration_ms: Arc<AtomicU64>,
    output_sample_rate: Arc<AtomicU32>,
    seek_target_ms: Arc<AtomicU64>,
    wake_signal: Arc<(Mutex<u64>, Condvar)>,
    controller: StreamController,
}

impl Default for AudioEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl AudioEngine {
    /// Zero-cost constructor: defers WASAPI/CPAL device initialization until native audio playback actually starts!
    /// Saves startup latency, avoids opening WASAPI when idle, and keeps idle CPU at 0.0%.
    pub fn new() -> Self {
        let pcm = Arc::new(Mutex::new(PcmBuffer {
            ring: VecDeque::new(),
            decode_finished: false,
            had_audio: false,
        }));
        let played_frames = Arc::new(AtomicU64::new(0));
        let is_playing = Arc::new(AtomicBool::new(false));
        let track_ended = Arc::new(AtomicBool::new(false));
        let volume_bits = Arc::new(AtomicU32::new(0.85_f32.to_bits()));
        let output_sample_rate = Arc::new(AtomicU32::new(48_000));
        let controller = StreamController::new(
            pcm.clone(),
            played_frames.clone(),
            is_playing.clone(),
            track_ended.clone(),
            volume_bits.clone(),
            output_sample_rate.clone(),
        );

        Self {
            playback_task: Arc::default(),
            preload_task: Arc::default(),
            pcm,
            played_frames,
            meta: Arc::new(Mutex::new(MetaStatus {
                status: "stopped".into(),
                bitrate_kbps: 0,
                error: None,
            })),
            preload: Arc::new(Mutex::new(None)),
            preload_gen: Arc::new(AtomicU64::new(0)),
            is_playing,
            user_paused: Arc::new(AtomicBool::new(false)),
            track_ended,
            volume_bits,
            generation: Arc::new(AtomicU64::new(0)),
            duration_ms: Arc::new(AtomicU64::new(0)),
            output_sample_rate,
            seek_target_ms: Arc::new(AtomicU64::new(NO_PENDING_SEEK)),
            wake_signal: Arc::new((Mutex::new(0), Condvar::new())),
            controller,
        }
    }

    fn notify_decoder(&self) {
        let (lock, cvar) = &*self.wake_signal;
        if let Ok(mut seq) = lock.lock() {
            *seq = seq.wrapping_add(1);
            cvar.notify_all();
        }
    }

    pub fn current_generation(&self) -> u64 {
        self.generation.load(Ordering::SeqCst)
    }

    pub fn begin_loading(&self, duration_hint_secs: f64) -> u64 {
        let track_gen = self.generation.fetch_add(1, Ordering::SeqCst) + 1;
        Self::cancel_task(&self.playback_task);
        self.controller.pause();
        self.is_playing.store(false, Ordering::SeqCst);
        self.user_paused.store(false, Ordering::SeqCst);
        self.track_ended.store(false, Ordering::SeqCst);
        self.seek_target_ms.store(NO_PENDING_SEEK, Ordering::SeqCst);
        let safe_dur = if duration_hint_secs.is_finite() {
            duration_hint_secs.max(0.0)
        } else {
            0.0
        };
        self.duration_ms
            .store((safe_dur * 1000.0) as u64, Ordering::SeqCst);
        self.played_frames.store(0, Ordering::SeqCst);
        if let Ok(mut buf) = self.pcm.lock() {
            buf.ring.clear();
            buf.decode_finished = false;
            buf.had_audio = false;
        }
        if let Ok(mut m) = self.meta.lock() {
            m.status = "loading".into();
            m.error = None;
            m.bitrate_kbps = 0;
        }
        self.notify_decoder();
        track_gen
    }

    fn cancel_task(slot: &Mutex<Option<tokio::task::AbortHandle>>) {
        if let Ok(mut task) = slot.lock() {
            if let Some(handle) = task.take() {
                handle.abort();
            }
        }
    }

    fn set_error(&self, track_gen: u64, err: String) {
        if let Ok(mut m) = self.meta.lock() {
            if self.current_generation() != track_gen {
                return;
            }
            self.is_playing.store(false, Ordering::SeqCst);
            m.status = "error".into();
            m.error = Some(err);
        }
    }

    /// Reserve the generation before returning to the caller. Network responses
    /// cannot reorder rapid Next/Previous commands on the managed thread pool.
    #[allow(clippy::too_many_arguments)]
    pub fn start_playback(
        &self,
        rt: &tokio::runtime::Runtime,
        client: Client,
        video_id: String,
        quality: String,
        session: Option<AccountSession>,
        duration_hint: f64,
        start_secs: f64,
    ) {
        let track_gen = self.begin_loading(duration_hint);
        if start_secs > 0.0 {
            self.seek(start_secs);
        }
        let cached = self.take_preloaded(&video_id, &quality);
        self.clear_preload();
        let engine = self.clone();
        let task = rt.spawn(async move {
            let mut last_err = "No playable audio stream".to_string();
            if let Some(preload) = cached {
                // A damaged preload is a cache miss, not a terminal playback error.
                if engine
                    .decode(
                        track_gen,
                        preload.bytes,
                        preload.bitrate_kbps,
                        preload.duration_secs,
                    )
                    .await
                    .is_ok()
                {
                    return;
                }
            }
            for refresh in [false, true] {
                if engine.current_generation() != track_gen {
                    return;
                }
                let resolve = async {
                    if refresh {
                        crate::innertube::get_audio_candidates_fresh(
                            &client,
                            &video_id,
                            &quality,
                            session.as_ref(),
                        )
                        .await
                    } else {
                        crate::innertube::get_audio_candidates(
                            &client,
                            &video_id,
                            &quality,
                            session.as_ref(),
                        )
                        .await
                    }
                };
                let candidates = match tokio::time::timeout(Duration::from_secs(8), resolve).await {
                    Ok(Ok(candidates)) => candidates,
                    Ok(Err(e)) => {
                        last_err = e;
                        continue;
                    }
                    Err(_) => {
                        last_err = "Audio lookup timed out".into();
                        continue;
                    }
                };
                for cand in candidates {
                    if engine.current_generation() != track_gen {
                        return;
                    }
                    let bytes = match download_candidate(
                        &client,
                        &cand,
                        track_gen,
                        &engine.generation,
                        MAX_DOWNLOAD_BYTES,
                    )
                    .await
                    {
                        Ok(bytes) => bytes,
                        Err(e) => {
                            last_err = e;
                            continue;
                        }
                    };
                    match engine
                        .decode(track_gen, bytes, cand.bitrate_kbps, cand.duration_secs)
                        .await
                    {
                        Ok(()) => return,
                        Err(e) => last_err = e,
                    }
                }
            }
            engine.set_error(track_gen, last_err);
        });
        if let Ok(mut slot) = self.playback_task.lock() {
            if self.current_generation() == track_gen {
                *slot = Some(task.abort_handle());
            } else {
                task.abort();
            }
        }
    }

    async fn decode(
        &self,
        track_gen: u64,
        bytes: Vec<u8>,
        bitrate: u32,
        duration: f64,
    ) -> Result<(), String> {
        let engine = self.clone();
        tokio::task::spawn_blocking(move || {
            if engine.current_generation() != track_gen {
                return Ok(());
            }
            if let Err(e) = engine.controller.ensure_ready() {
                // Another network request cannot repair a missing output device.
                engine.set_error(track_gen, e);
                return Ok(());
            }
            if let Ok(mut m) = engine.meta.lock() {
                if engine.current_generation() != track_gen {
                    return Ok(());
                }
                m.bitrate_kbps = bitrate;
                if duration.is_finite() && duration > 0.0 {
                    engine
                        .duration_ms
                        .store((duration * 1000.0) as u64, Ordering::Relaxed);
                }
            }
            let result = decode_mp4_audio_track(
                bytes,
                track_gen,
                engine.generation.clone(),
                engine.pcm.clone(),
                engine.played_frames.clone(),
                engine.meta.clone(),
                engine.is_playing.clone(),
                engine.user_paused.clone(),
                engine.duration_ms.clone(),
                engine.output_sample_rate.clone(),
                engine.seek_target_ms.clone(),
                engine.wake_signal.clone(),
                engine.controller.clone(),
            );
            if let Err(ref e) = result {
                if engine.is_playing.load(Ordering::SeqCst)
                    || engine.user_paused.load(Ordering::SeqCst)
                {
                    engine.set_error(track_gen, e.clone());
                    return Ok(());
                }
                if let Ok(mut buf) = engine.pcm.lock() {
                    if engine.current_generation() == track_gen {
                        buf.ring.clear();
                        buf.decode_finished = false;
                        buf.had_audio = false;
                        // A failed decoder may already have consumed the resume seek.
                        let frames = engine.played_frames.load(Ordering::Relaxed);
                        if frames > 0 {
                            let ms = frames.saturating_mul(1000)
                                / u64::from(engine.controller.current_rate());
                            let _ = engine.seek_target_ms.compare_exchange(
                                NO_PENDING_SEEK,
                                ms,
                                Ordering::SeqCst,
                                Ordering::SeqCst,
                            );
                        }
                    }
                }
            }
            result
        })
        .await
        .map_err(|_| "Audio decoder stopped".to_owned())?
    }

    pub fn has_preloaded(&self, video_id: &str, quality: &str) -> bool {
        self.preload
            .lock()
            .ok()
            .and_then(|g| {
                g.as_ref()
                    .map(|p| p.video_id == video_id && p.quality == quality)
            })
            .unwrap_or(false)
    }

    pub fn store_preloaded(&self, item: PreloadedAudio) {
        if item.bytes.len() <= MAX_PRELOAD_BYTES {
            if let Ok(mut g) = self.preload.lock() {
                *g = Some(item);
            }
        }
    }

    pub fn take_preloaded(&self, video_id: &str, quality: &str) -> Option<PreloadedAudio> {
        let mut g = self.preload.lock().ok()?;
        let matches = g
            .as_ref()
            .map(|p| p.video_id == video_id && p.quality == quality)
            .unwrap_or(false);
        if matches {
            g.take()
        } else {
            None
        }
    }

    pub fn clear_preload(&self) {
        self.preload_gen.fetch_add(1, Ordering::SeqCst);
        Self::cancel_task(&self.preload_task);
        if let Ok(mut g) = self.preload.lock() {
            *g = None;
        }
    }

    pub fn preload_async(
        &self,
        rt: &tokio::runtime::Runtime,
        client: Client,
        video_id: String,
        quality: String,
        session: Option<AccountSession>,
    ) {
        if self.has_preloaded(&video_id, &quality) {
            return;
        }
        self.clear_preload();
        let pgen = self.preload_gen.load(Ordering::SeqCst);
        let preload = self.preload.clone();
        let preload_gen = self.preload_gen.clone();
        let task = rt.spawn(async move {
            let Ok(candidates) = crate::innertube::get_audio_candidates(
                &client,
                &video_id,
                &quality,
                session.as_ref(),
            )
            .await
            else {
                return;
            };
            // Never cache a lower tier merely because the preferred one exceeds
            // the RAM budget or fails. Foreground playback can retry in full.
            let Some(cand) = preferred_preload(&candidates) else {
                return;
            };
            let Ok(bytes) =
                download_candidate(&client, cand, pgen, &preload_gen, MAX_PRELOAD_BYTES).await
            else {
                return;
            };
            if let Ok(mut slot) = preload.lock() {
                if preload_gen.load(Ordering::SeqCst) == pgen {
                    *slot = Some(PreloadedAudio {
                        video_id,
                        quality,
                        bytes,
                        bitrate_kbps: cand.bitrate_kbps,
                        itag: cand.itag,
                        duration_secs: cand.duration_secs,
                    });
                }
            }
        });
        if let Ok(mut slot) = self.preload_task.lock() {
            if self.preload_gen.load(Ordering::SeqCst) == pgen {
                *slot = Some(task.abort_handle());
            } else {
                task.abort();
            }
        }
    }

    pub fn play(&self, rt: &tokio::runtime::Runtime) {
        self.user_paused.store(false, Ordering::SeqCst);
        let at_end = self
            .pcm
            .lock()
            .is_ok_and(|buf| buf.decode_finished && buf.ring.is_empty());
        if at_end {
            self.seek(0.0);
        }
        self.restart_output(rt, "paused");
    }

    pub fn recover_output_if_needed(&self, rt: &tokio::runtime::Runtime) {
        if self.controller.is_broken() && self.is_playing.load(Ordering::Acquire) {
            self.restart_output(rt, "playing");
        }
    }

    // Opening a disconnected device can take seconds. Never wait for the
    // controller on the WinUI thread, including when polling playback state.
    fn restart_output(&self, rt: &tokio::runtime::Runtime, expected: &str) {
        let track_gen = self.current_generation();
        {
            let Ok(mut m) = self.meta.lock() else { return };
            if m.status != expected || self.current_generation() != track_gen {
                return;
            }
            m.status = "loading".into();
            self.is_playing.store(false, Ordering::SeqCst);
        }
        let engine = self.clone();
        rt.spawn_blocking(move || {
            if engine.current_generation() != track_gen {
                return;
            }
            let old_rate = engine.controller.current_rate();
            let result = engine.controller.start();
            if let Ok(mut m) = engine.meta.lock() {
                if engine.current_generation() != track_gen {
                    return;
                }
                if engine.user_paused.load(Ordering::SeqCst) {
                    engine.controller.pause();
                    m.status = "paused".into();
                    return;
                }
                match result {
                    Ok(rate) => {
                        if rate != old_rate {
                            let frames = engine.played_frames.load(Ordering::Relaxed);
                            engine.seek(frames as f64 / old_rate as f64);
                        }
                        engine.is_playing.store(true, Ordering::SeqCst);
                        m.status = "playing".into();
                    }
                    Err(e) => {
                        m.status = "error".into();
                        m.error = Some(e);
                    }
                }
            }
            engine.notify_decoder();
        });
    }

    pub fn pause(&self) {
        self.user_paused.store(true, Ordering::SeqCst);
        self.is_playing.store(false, Ordering::SeqCst);
        self.controller.pause();
        if let Ok(mut m) = self.meta.lock() {
            if m.status == "playing" {
                m.status = "paused".into();
            }
        }
    }

    pub fn stop(&self) {
        self.generation.fetch_add(1, Ordering::SeqCst);
        Self::cancel_task(&self.playback_task);
        self.clear_preload();
        self.is_playing.store(false, Ordering::SeqCst);
        self.user_paused.store(false, Ordering::SeqCst);
        self.track_ended.store(false, Ordering::SeqCst);
        self.seek_target_ms.store(NO_PENDING_SEEK, Ordering::SeqCst);
        self.controller.drop_stream();
        self.played_frames.store(0, Ordering::SeqCst);
        if let Ok(mut buf) = self.pcm.lock() {
            buf.ring.clear();
            buf.ring.shrink_to_fit();
            buf.decode_finished = false;
            buf.had_audio = false;
        }
        if let Ok(mut m) = self.meta.lock() {
            m.status = "stopped".into();
            m.error = None;
        }
        self.notify_decoder();
    }

    pub fn set_volume(&self, volume: f32) {
        let safe = if volume.is_finite() {
            volume.clamp(0.0, 1.0)
        } else {
            0.0
        };
        self.volume_bits.store(safe.to_bits(), Ordering::Relaxed);
    }

    pub fn seek(&self, seconds: f64) {
        if !seconds.is_finite() {
            return;
        }
        let dur_ms = self.duration_ms.load(Ordering::Relaxed);
        let max_secs = if dur_ms > 0 {
            dur_ms as f64 / 1000.0
        } else {
            86_400.0
        };
        let clamped_secs = seconds.clamp(0.0, max_secs);
        let sample_rate = self.output_sample_rate.load(Ordering::Relaxed).max(1);
        let target_frame = (clamped_secs * sample_rate as f64) as u64;
        let target_ms = ((clamped_secs * 1000.0) as u64).min(NO_PENDING_SEEK - 1);

        if let Ok(mut buf) = self.pcm.lock() {
            self.seek_target_ms.store(target_ms, Ordering::SeqCst);
            self.track_ended.store(false, Ordering::SeqCst);
            self.played_frames.store(target_frame, Ordering::SeqCst);
            buf.ring.clear();
            buf.decode_finished = false;
        }
        self.notify_decoder();
    }

    pub fn snapshot(&self) -> PlaybackSnapshot {
        let gen_before = self.generation.load(Ordering::SeqCst);

        let sample_rate = self.output_sample_rate.load(Ordering::Relaxed).max(1) as f64;
        let pos = self.played_frames.load(Ordering::Relaxed) as f64 / sample_rate;
        let duration_secs = self.duration_ms.load(Ordering::Relaxed) as f64 / 1000.0;

        let track_ended = self.track_ended.swap(false, Ordering::SeqCst);
        let same_gen = self.generation.load(Ordering::SeqCst) == gen_before;
        if track_ended && same_gen {
            self.controller.pause();
        }
        let m = self
            .meta
            .lock()
            .map(|mut g| {
                if same_gen && track_ended && g.status == "playing" {
                    g.status = "paused".into();
                }
                g.clone()
            })
            .unwrap_or(MetaStatus {
                status: "stopped".into(),
                bitrate_kbps: 0,
                error: None,
            });

        PlaybackSnapshot {
            status: m.status,
            position_secs: pos,
            duration_secs,
            track_ended: track_ended && same_gen,
            bitrate_kbps: m.bitrate_kbps,
            error: m.error,
        }
    }
}

fn preferred_preload(candidates: &[AudioStreamCandidate]) -> Option<&AudioStreamCandidate> {
    candidates.first().filter(|c| {
        c.prefer_chunked && c.content_length.unwrap_or_default() <= MAX_PRELOAD_BYTES as u64
    })
}

pub(crate) async fn download_candidate(
    client: &Client,
    cand: &AudioStreamCandidate,
    track_gen: u64,
    generation: &Arc<AtomicU64>,
    max_bytes: usize,
) -> Result<Vec<u8>, String> {
    const CHUNK: u64 = 1_048_576;
    let mut total = cand.content_length.filter(|n| *n > 0);
    if total.is_some_and(|n| n > max_bytes as u64) {
        return Err("Audio stream exceeds maximum size".into());
    }
    let mut out = Vec::new();
    let mut retries = 1;
    loop {
        let start = out.len() as u64;
        let end = (start + CHUNK).min(total.unwrap_or(u64::MAX)) - 1;
        if generation.load(Ordering::SeqCst) != track_gen {
            return Err("cancelled".into());
        }
        let mut req = client
            .get(&cand.url)
            .header("User-Agent", &cand.user_agent)
            .header("Accept-Encoding", "identity")
            .timeout(Duration::from_secs(if cand.prefer_chunked {
                8
            } else {
                20
            }));
        if cand.prefer_chunked {
            req = req.header("Range", format!("bytes={start}-{end}"));
        }
        if let Some(ref cookie) = cand.cookie {
            req = req.header("Cookie", cookie);
        }
        if let Some(ref origin) = cand.origin {
            req = req
                .header("Origin", origin)
                .header("Referer", format!("{origin}/"));
        }

        // Keep the last verified byte offset on transient network failures.
        // Never include a signed media URL in an error returned across FFI.
        let result = match req.send().await {
            Ok(resp) if resp.status().is_server_error() || resp.status().as_u16() == 408 => {
                Err(format!("HTTP {}", resp.status()))
            }
            Ok(mut resp) => {
                let status = resp.status();
                let expected_end = match status {
                    reqwest::StatusCode::OK if start == 0 => {
                        // Some servers ignore the initial Range request.
                        total.or_else(|| resp.content_length())
                    }
                    reqwest::StatusCode::PARTIAL_CONTENT => {
                        let (first, last, size) = resp
                            .headers()
                            .get(reqwest::header::CONTENT_RANGE)
                            .and_then(|h| h.to_str().ok())
                            .and_then(parse_content_range)
                            .ok_or("Invalid audio content range")?;
                        if first != start || total.is_some_and(|n| n != size) {
                            return Err("Mismatched audio content range".into());
                        }
                        total = Some(size);
                        Some(last + 1)
                    }
                    _ => return Err(format!("Unexpected audio response: HTTP {status}")),
                };
                if total.or(expected_end).is_some_and(|n| n > max_bytes as u64)
                    || resp
                        .content_length()
                        .is_some_and(|n| n > max_bytes as u64 - start)
                {
                    return Err("Audio stream exceeds maximum size".into());
                }
                if let Some(size) = total.or(expected_end) {
                    out.reserve_exact(size as usize - out.len());
                }
                loop {
                    match resp.chunk().await {
                        Ok(Some(bytes)) => {
                            if generation.load(Ordering::SeqCst) != track_gen {
                                return Err("cancelled".into());
                            }
                            if out.len().saturating_add(bytes.len())
                                > expected_end.unwrap_or(max_bytes as u64) as usize
                            {
                                return Err("Oversized audio response".into());
                            }
                            out.extend_from_slice(&bytes);
                        }
                        Ok(None)
                            if !out.is_empty()
                                && expected_end.is_none_or(|n| n == out.len() as u64) =>
                        {
                            break Ok(());
                        }
                        _ => break Err("Truncated audio response".to_owned()),
                    }
                }
            }
            Err(_) => Err("Audio connection failed".into()),
        };
        if let Err(e) = result {
            if retries == 0 {
                return Err(e);
            }
            retries -= 1;
            out.truncate(start as usize);
            tokio::time::sleep(Duration::from_millis(200)).await;
            continue;
        }
        if total.is_none_or(|n| n == out.len() as u64) {
            return Ok(out);
        }
    }
}

fn parse_content_range(header: &str) -> Option<(u64, u64, u64)> {
    let (range, total) = header.strip_prefix("bytes ")?.split_once('/')?;
    let (first, last) = range.split_once('-')?;
    let (first, last, total) = (first.parse().ok()?, last.parse().ok()?, total.parse().ok()?);
    (first <= last && last < total).then_some((first, last, total))
}

fn copy_decoded_interleaved<'a>(
    sample_buf: &'a mut Option<(SampleBuffer<f32>, SignalSpec)>,
    decoded: AudioBufferRef<'_>,
) -> &'a [f32] {
    let spec = *decoded.spec();
    let channels = spec.channels.count().max(1);
    let needed_samples = decoded.capacity().max(decoded.frames()) * channels;
    let needs_realloc = match sample_buf {
        Some((sb, prev_spec)) => sb.capacity() < needed_samples || *prev_spec != spec,
        None => true,
    };
    if needs_realloc {
        *sample_buf = Some((
            SampleBuffer::<f32>::new(decoded.capacity().max(decoded.frames()) as u64, spec),
            spec,
        ));
    }
    let (sb, _) = sample_buf.as_mut().expect("sample_buf initialized");
    sb.copy_interleaved_ref(decoded);
    sb.samples()
}

pub fn decode_mp4_to_pcm_test(data: Vec<u8>) -> Result<usize, String> {
    let cursor = Cursor::new(data);
    let mss = MediaSourceStream::new(Box::new(cursor), Default::default());
    let mut hint = Hint::new();
    hint.with_extension("mp4");

    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .map_err(|e| format!("probe err: {e}"))?;

    let mut format = probed.format;
    let track = find_audio_track(format.tracks()).ok_or("No audio track found in MP4")?;
    let track_id = track.id;
    let codec_params = track.codec_params.clone();

    let mut decoder = symphonia::default::get_codecs()
        .make(&codec_params, &DecoderOptions::default())
        .map_err(|e| format!("decoder err: {e}"))?;

    let mut decoded_samples = 0usize;
    let mut sb: Option<(SampleBuffer<f32>, SignalSpec)> = None;
    for _ in 0..400 {
        let Ok(packet) = format.next_packet() else {
            break;
        };
        if packet.track_id() != track_id {
            continue;
        }
        if let Ok(decoded) = decoder.decode(&packet) {
            let samples = copy_decoded_interleaved(&mut sb, decoded);
            decoded_samples += samples.len();
        }
    }
    Ok(decoded_samples)
}

fn find_audio_track(
    tracks: &[symphonia::core::formats::Track],
) -> Option<&symphonia::core::formats::Track> {
    tracks
        .iter()
        .find(|t| t.codec_params.codec == CODEC_TYPE_AAC)
        .or_else(|| {
            tracks.iter().find(|t| {
                t.codec_params.codec != CODEC_TYPE_NULL && t.codec_params.channels.is_some()
            })
        })
        .or_else(|| {
            tracks
                .iter()
                .find(|t| t.codec_params.codec != CODEC_TYPE_NULL)
        })
}

/// Stateful streaming linear stereo resampler that preserves phase and the previous
/// stereo frame across packet boundaries (eliminating ~43 Hz per-packet clicks and drift).
struct StreamingResampler {
    src_rate: u32,
    dst_rate: u32,
    pos: f64,
    prev_frame: [f32; 2],
    has_prev: bool,
}

impl StreamingResampler {
    fn new() -> Self {
        Self {
            src_rate: 0,
            dst_rate: 0,
            pos: 0.0,
            prev_frame: [0.0, 0.0],
            has_prev: false,
        }
    }

    fn reset(&mut self) {
        self.pos = 0.0;
        self.prev_frame = [0.0, 0.0];
        self.has_prev = false;
    }

    fn process_into(&mut self, stereo: &[f32], src_rate: u32, dst_rate: u32, out: &mut Vec<f32>) {
        if stereo.len() < 2 {
            return;
        }
        if src_rate == 0 || dst_rate == 0 || src_rate == dst_rate {
            self.src_rate = src_rate;
            self.dst_rate = dst_rate;
            self.has_prev = false;
            self.pos = 0.0;
            out.extend_from_slice(stereo);
            return;
        }
        if self.src_rate != src_rate || self.dst_rate != dst_rate {
            self.src_rate = src_rate;
            self.dst_rate = dst_rate;
            self.reset();
        }

        let frames = stereo.len() / 2;
        if frames == 0 {
            return;
        }
        let step = src_rate as f64 / dst_rate as f64;

        // First packet initializes prev_frame at index -1 with frame 0 so pos starts cleanly at 0.0
        if !self.has_prev {
            self.prev_frame = [stereo[0], stereo[1]];
            self.has_prev = true;
            self.pos = 0.0;
        }

        let limit = (frames as f64) - 1.0;
        while self.pos < limit {
            let (l0, r0, l1, r1, frac) = if self.pos < 0.0 {
                let frac = (self.pos + 1.0) as f32;
                (
                    self.prev_frame[0],
                    self.prev_frame[1],
                    stereo[0],
                    stereo[1],
                    frac,
                )
            } else {
                let idx = self.pos as usize;
                let next = (idx + 1).min(frames - 1);
                let frac = (self.pos - idx as f64) as f32;
                (
                    stereo[idx * 2],
                    stereo[idx * 2 + 1],
                    stereo[next * 2],
                    stereo[next * 2 + 1],
                    frac,
                )
            };
            out.push(l0 + (l1 - l0) * frac);
            out.push(r0 + (r1 - r0) * frac);
            self.pos += step;
        }

        // Carry the last frame into the next packet at virtual index -1
        let last_base = (frames - 1) * 2;
        self.prev_frame = [stereo[last_base], stereo[last_base + 1]];
        self.pos -= frames as f64;
    }
}

fn downmix_to_stereo_into(raw: &[f32], channels: usize, out: &mut Vec<f32>) {
    out.clear();
    if channels == 0 {
        return;
    }
    let frames = raw.len() / channels;
    out.reserve(frames * 2);
    const SQRT_HALF: f32 = std::f32::consts::FRAC_1_SQRT_2;
    match channels {
        1 => {
            for &s in raw {
                out.push(s);
                out.push(s);
            }
        }
        2 => {
            out.extend_from_slice(raw);
        }
        6 => {
            // Standard 5.1 layout (FL, FR, FC, LFE, BL/SL, BR/SR) -> stereo preserving center vocals
            for f in 0..frames {
                let base = f * 6;
                let fl = raw[base];
                let fr = raw[base + 1];
                let fc = raw[base + 2];
                let bl = raw[base + 4];
                let br = raw[base + 5];
                out.push((fl + fc * SQRT_HALF + bl * SQRT_HALF).clamp(-1.0, 1.0));
                out.push((fr + fc * SQRT_HALF + br * SQRT_HALF).clamp(-1.0, 1.0));
            }
        }
        _ => {
            for f in 0..frames {
                let base = f * channels;
                out.push(raw[base]);
                out.push(raw[base + 1]);
            }
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn decode_mp4_audio_track(
    data: Vec<u8>,
    track_gen: u64,
    generation: Arc<AtomicU64>,
    pcm: Arc<Mutex<PcmBuffer>>,
    played_frames: Arc<AtomicU64>,
    meta: Arc<Mutex<MetaStatus>>,
    is_playing: Arc<AtomicBool>,
    user_paused: Arc<AtomicBool>,
    duration_ms: Arc<AtomicU64>,
    output_sample_rate: Arc<AtomicU32>,
    seek_target_ms: Arc<AtomicU64>,
    wake_signal: Arc<(Mutex<u64>, Condvar)>,
    controller: StreamController,
) -> Result<(), String> {
    if generation.load(Ordering::SeqCst) != track_gen {
        return Ok(());
    }

    let cursor = Cursor::new(data);
    let mss = MediaSourceStream::new(Box::new(cursor), Default::default());
    let mut hint = Hint::new();
    hint.with_extension("mp4");

    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .map_err(|e| format!("Failed to read audio: {e}"))?;

    let mut format = probed.format;
    let track = find_audio_track(format.tracks()).ok_or("No AAC audio track found in stream")?;
    let track_id = track.id;
    let codec_params = track.codec_params.clone();

    if generation.load(Ordering::SeqCst) != track_gen {
        return Ok(());
    }

    if let (Some(n_frames), Some(sr)) = (codec_params.n_frames, codec_params.sample_rate) {
        if sr > 0 && generation.load(Ordering::SeqCst) == track_gen {
            let secs = n_frames as f64 / sr as f64;
            if secs.is_finite() && secs > 0.0 {
                duration_ms.store((secs * 1000.0) as u64, Ordering::Relaxed);
            }
        }
    }

    let mut decoder = symphonia::default::get_codecs()
        .make(&codec_params, &DecoderOptions::default())
        .map_err(|e| format!("Failed to create AAC decoder: {e}"))?;

    let mut target_rate = controller.current_rate();
    let mut ring_high_water_samples = (target_rate as usize).saturating_mul(4); // 2.0s stereo samples
    let mut start_threshold_samples = ((target_rate as usize) / 6).max(4096) * 2; // ~0.16s stereo samples

    // Pre-allocate ring buffer once to avoid reallocations under the real-time pcm lock
    if let Ok(mut buf) = pcm.lock() {
        let desired_cap = ring_high_water_samples + (target_rate as usize / 2);
        let cur_cap = buf.ring.capacity();
        if cur_cap < desired_cap {
            let additional = desired_cap.saturating_sub(buf.ring.len());
            buf.ring.reserve(additional);
        }
    }

    let mut started_playback = false;
    let mut reached_eof = false;
    let mut sample_buf: Option<(SampleBuffer<f32>, SignalSpec)> = None;
    let mut stereo_scratch: Vec<f32> = Vec::with_capacity(4096);
    let mut pending_batch: Vec<f32> = Vec::with_capacity(target_rate as usize / 2);
    let mut resampler = StreamingResampler::new();

    let start_playback_if_needed = |started_playback: &mut bool| -> Result<(), String> {
        if *started_playback {
            return Ok(());
        }
        *started_playback = true;
        if user_paused.load(Ordering::SeqCst) {
            if let Ok(mut m) = meta.lock() {
                if generation.load(Ordering::SeqCst) == track_gen {
                    is_playing.store(false, Ordering::SeqCst);
                    m.status = "paused".into();
                }
            }
            return Ok(());
        }
        controller.start()?;
        if generation.load(Ordering::SeqCst) != track_gen {
            return Ok(());
        }
        if let Ok(mut m) = meta.lock() {
            if generation.load(Ordering::SeqCst) == track_gen {
                let playing = !user_paused.load(Ordering::SeqCst);
                is_playing.store(playing, Ordering::SeqCst);
                m.status = if playing { "playing" } else { "paused" }.into();
            }
        }
        Ok(())
    };

    loop {
        if generation.load(Ordering::SeqCst) != track_gen {
            return Ok(());
        }

        // Track live WASAPI output rate changes (e.g. switching between 44.1kHz Bluetooth and 48kHz speakers)
        let live_rate = output_sample_rate.load(Ordering::Relaxed).max(1);
        if live_rate != target_rate {
            target_rate = live_rate;
            ring_high_water_samples = (target_rate as usize).saturating_mul(4);
            start_threshold_samples = ((target_rate as usize) / 6).max(4096) * 2;
            resampler.reset();
        }

        // 1. Handle any instant seek request from the UI / SMTC immediately!
        let req_seek = if seek_target_ms.load(Ordering::Acquire) == NO_PENDING_SEEK {
            NO_PENDING_SEEK
        } else {
            let _guard = pcm.lock().map_err(|_| "Audio buffer unavailable")?;
            if generation.load(Ordering::SeqCst) != track_gen {
                return Ok(());
            }
            seek_target_ms.swap(NO_PENDING_SEEK, Ordering::SeqCst)
        };
        if req_seek != NO_PENDING_SEEK {
            let seek_time = Time::new(req_seek / 1000, ((req_seek % 1000) as f64) / 1000.0);
            let seek_res = format
                .seek(
                    SeekMode::Accurate,
                    SeekTo::Time {
                        time: seek_time,
                        track_id: Some(track_id),
                    },
                )
                .or_else(|_| {
                    format.seek(
                        SeekMode::Coarse,
                        SeekTo::Time {
                            time: seek_time,
                            track_id: Some(track_id),
                        },
                    )
                });
            match seek_res {
                Ok(seeked_to) => {
                    decoder.reset();
                    resampler.reset();
                    pending_batch.clear();
                    reached_eof = false;
                    let actual_secs = codec_params
                        .time_base
                        .map(|tb| {
                            let t = tb.calc_time(seeked_to.actual_ts);
                            t.seconds as f64 + t.frac
                        })
                        .filter(|s| s.is_finite() && *s >= 0.0)
                        .unwrap_or(req_seek as f64 / 1000.0);
                    let target_frame = (actual_secs * target_rate as f64) as u64;
                    if let Ok(mut buf) = pcm.lock() {
                        if generation.load(Ordering::SeqCst) != track_gen {
                            return Ok(());
                        }
                        played_frames.store(target_frame, Ordering::SeqCst);
                        buf.ring.clear();
                        buf.decode_finished = false;
                    }
                }
                Err(_) => {
                    // Restore decode_finished so a failed seek after EOF never hangs permanently
                    if let Ok(mut buf) = pcm.lock() {
                        if generation.load(Ordering::SeqCst) != track_gen {
                            return Ok(());
                        }
                        buf.decode_finished = reached_eof;
                    }
                }
            }
        }

        // 2. Backpressure: never decode ahead more than ~2 seconds into RAM (~768 KB!)
        // Wait atomically with wake_signal sequence to prevent lost wakeups and achieve 0% idle CPU.
        let ring_len = pcm.lock().map(|b| b.ring.len()).unwrap_or(0);
        if reached_eof || ring_len >= ring_high_water_samples {
            let (lock, cvar) = &*wake_signal;
            if let Ok(mut seq_guard) = lock.lock() {
                let observed_seq = *seq_guard;
                // Re-check all wake conditions while holding wake_signal lock
                if generation.load(Ordering::SeqCst) != track_gen
                    || seek_target_ms.load(Ordering::SeqCst) != NO_PENDING_SEEK
                {
                    continue;
                }
                if reached_eof {
                    // Release transient decode scratch capacity while parked at EOF
                    if pending_batch.capacity() > 0 {
                        pending_batch.clear();
                        pending_batch.shrink_to_fit();
                    }
                    if stereo_scratch.capacity() > 0 {
                        stereo_scratch.clear();
                        stereo_scratch.shrink_to_fit();
                    }
                    // At EOF, sleep with 0 wakeups/sec until seek, new track, or stop wakes us!
                    while *seq_guard == observed_seq
                        && generation.load(Ordering::SeqCst) == track_gen
                        && seek_target_ms.load(Ordering::SeqCst) == NO_PENDING_SEEK
                    {
                        seq_guard = match cvar.wait(seq_guard) {
                            Ok(g) => g,
                            Err(_) => return Ok(()),
                        };
                    }
                } else if !is_playing.load(Ordering::Relaxed) {
                    // Paused with full ring: sleep with 0 wakeups/sec until resumed, sought, or stopped
                    while *seq_guard == observed_seq
                        && generation.load(Ordering::SeqCst) == track_gen
                        && seek_target_ms.load(Ordering::SeqCst) == NO_PENDING_SEEK
                        && !is_playing.load(Ordering::Relaxed)
                    {
                        seq_guard = match cvar.wait(seq_guard) {
                            Ok(g) => g,
                            Err(_) => return Ok(()),
                        };
                    }
                } else {
                    // Actively playing with full ring: wake periodically as WASAPI drains the ring
                    let _ = cvar.wait_timeout(seq_guard, Duration::from_millis(160));
                }
            }
            continue;
        }

        let packet = match format.next_packet() {
            Ok(p) => p,
            Err(SymphoniaError::IoError(ref e))
                if e.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                let has_audio = if let Ok(mut buf) = pcm.lock() {
                    if generation.load(Ordering::SeqCst) != track_gen {
                        return Ok(());
                    }
                    if seek_target_ms.load(Ordering::SeqCst) != NO_PENDING_SEEK {
                        continue;
                    }
                    if !pending_batch.is_empty() {
                        buf.ring.extend(pending_batch.drain(..));
                        buf.had_audio = true;
                    }
                    buf.decode_finished = true;
                    buf.had_audio
                } else {
                    false
                };
                if !started_playback {
                    if has_audio {
                        start_playback_if_needed(&mut started_playback)?;
                    } else {
                        return Err("Audio stream contained no decodable frames".into());
                    }
                }
                reached_eof = true;
                continue;
            }
            Err(e) => return Err(format!("Audio demux failed: {e}")),
        };

        if packet.track_id() != track_id {
            continue;
        }

        let decoded = match decoder.decode(&packet) {
            Ok(d) => d,
            Err(SymphoniaError::DecodeError(_)) => continue,
            Err(e) => return Err(format!("Audio decode failed: {e}")),
        };

        let spec = *decoded.spec();
        let src_rate = spec.rate;
        let channels = spec.channels.count().max(1);
        let raw = copy_decoded_interleaved(&mut sample_buf, decoded);

        if channels == 2 {
            resampler.process_into(raw, src_rate, target_rate, &mut pending_batch);
        } else {
            downmix_to_stereo_into(raw, channels, &mut stereo_scratch);
            resampler.process_into(&stereo_scratch, src_rate, target_rate, &mut pending_batch);
        }

        // Flush quickly for low latency on start, then in ~0.2s chunks to minimize lock contention
        let flush_size = if started_playback {
            (target_rate as usize / 5) * 2
        } else {
            start_threshold_samples
        };

        if pending_batch.len() >= flush_size {
            if generation.load(Ordering::SeqCst) != track_gen {
                return Ok(());
            }
            // Do not flush pre-seek audio into ring if a seek just arrived
            if seek_target_ms.load(Ordering::SeqCst) != NO_PENDING_SEEK {
                pending_batch.clear();
                continue;
            }
            if let Ok(mut buf) = pcm.lock() {
                if generation.load(Ordering::SeqCst) != track_gen {
                    return Ok(());
                }
                if seek_target_ms.load(Ordering::SeqCst) == NO_PENDING_SEEK {
                    buf.ring.extend(pending_batch.drain(..));
                    buf.had_audio = true;
                } else {
                    pending_batch.clear();
                    continue;
                }
            }

            start_playback_if_needed(&mut started_playback)?;
        }
    }
}

fn init_cpal_stream(
    pcm: Arc<Mutex<PcmBuffer>>,
    played_frames: Arc<AtomicU64>,
    is_playing: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
    stream_broken: Arc<AtomicBool>,
) -> Result<(Stream, u32), String> {
    let host = cpal::default_host();
    let device = host
        .default_output_device()
        .ok_or("No audio output device found")?;
    let default_cfg = device
        .default_output_config()
        .map_err(|e| format!("Failed to get audio output config: {e}"))?;

    let sample_rate = default_cfg.sample_rate().0;
    let out_channels = default_cfg.channels() as usize;
    let sample_format = default_cfg.sample_format();
    let config: StreamConfig = default_cfg.into();

    let broken_cb = stream_broken;
    let err_fn = move |err| {
        eprintln!("WASAPI error: {err}");
        broken_cb.store(true, Ordering::Release);
    };

    // Pre-allocate scratch buffer for non-F32 devices so the real-time callback avoids heap allocation
    let initial_scratch_cap = ((sample_rate as usize / 10).max(4096)) * out_channels.max(2);

    let stream = match sample_format {
        SampleFormat::F32 => device
            .build_output_stream(
                &config,
                move |data: &mut [f32], _| {
                    fill_output_f32(
                        data,
                        out_channels,
                        &pcm,
                        &played_frames,
                        &is_playing,
                        &track_ended,
                        &volume_bits,
                    );
                },
                err_fn,
                None,
            )
            .map_err(|e| format!("F32 stream error: {e}"))?,
        SampleFormat::I16 => {
            let mut scratch = Vec::<f32>::with_capacity(initial_scratch_cap);
            device
                .build_output_stream(
                    &config,
                    move |data: &mut [i16], _| {
                        scratch.resize(data.len(), 0.0);
                        fill_output_f32(
                            &mut scratch,
                            out_channels,
                            &pcm,
                            &played_frames,
                            &is_playing,
                            &track_ended,
                            &volume_bits,
                        );
                        for (dst, &s) in data.iter_mut().zip(scratch.iter()) {
                            *dst = (s.clamp(-1.0, 1.0) * i16::MAX as f32) as i16;
                        }
                    },
                    err_fn,
                    None,
                )
                .map_err(|e| format!("I16 stream error: {e}"))?
        }
        SampleFormat::I32 => {
            let mut scratch = Vec::<f32>::with_capacity(initial_scratch_cap);
            device
                .build_output_stream(
                    &config,
                    move |data: &mut [i32], _| {
                        scratch.resize(data.len(), 0.0);
                        fill_output_f32(
                            &mut scratch,
                            out_channels,
                            &pcm,
                            &played_frames,
                            &is_playing,
                            &track_ended,
                            &volume_bits,
                        );
                        for (dst, &s) in data.iter_mut().zip(scratch.iter()) {
                            *dst = (s.clamp(-1.0, 1.0) as f64 * i32::MAX as f64) as i32;
                        }
                    },
                    err_fn,
                    None,
                )
                .map_err(|e| format!("I32 stream error: {e}"))?
        }
        SampleFormat::U16 => {
            let mut scratch = Vec::<f32>::with_capacity(initial_scratch_cap);
            device
                .build_output_stream(
                    &config,
                    move |data: &mut [u16], _| {
                        scratch.resize(data.len(), 0.0);
                        fill_output_f32(
                            &mut scratch,
                            out_channels,
                            &pcm,
                            &played_frames,
                            &is_playing,
                            &track_ended,
                            &volume_bits,
                        );
                        for (dst, &s) in data.iter_mut().zip(scratch.iter()) {
                            *dst = (((s.clamp(-1.0, 1.0) + 1.0) * 0.5) * u16::MAX as f32) as u16;
                        }
                    },
                    err_fn,
                    None,
                )
                .map_err(|e| format!("U16 stream error: {e}"))?
        }
        other => return Err(format!("Unsupported audio sample format: {other:?}")),
    };

    // Start paused so WASAPI stays 100% dormant (0.0% CPU) until playback actually starts!
    let _ = stream.pause();

    Ok((stream, sample_rate))
}

fn fill_output_f32(
    data: &mut [f32],
    out_channels: usize,
    pcm: &Arc<Mutex<PcmBuffer>>,
    played_frames: &Arc<AtomicU64>,
    is_playing: &Arc<AtomicBool>,
    track_ended: &Arc<AtomicBool>,
    volume_bits: &Arc<AtomicU32>,
) {
    if out_channels == 0 || !is_playing.load(Ordering::Relaxed) {
        data.fill(0.0);
        return;
    }

    let raw_vol = f32::from_bits(volume_bits.load(Ordering::Relaxed));
    let safe_vol = if raw_vol.is_finite() {
        raw_vol.clamp(0.0, 1.0)
    } else {
        0.0
    };
    let gain = safe_vol * safe_vol;

    let Ok(mut buf) = pcm.try_lock() else {
        data.fill(0.0);
        return;
    };

    let out_frames = data.len() / out_channels;
    let mut frames_consumed: u64 = 0;

    for frame in 0..out_frames {
        let base = frame * out_channels;
        if buf.ring.len() >= 2 {
            let l = buf.ring.pop_front().unwrap_or(0.0) * gain;
            let r = buf.ring.pop_front().unwrap_or(0.0) * gain;
            frames_consumed += 1;

            if out_channels == 1 {
                data[base] = (l + r) * 0.5;
            } else {
                data[base] = l;
                data[base + 1] = r;
                for ch in 2..out_channels {
                    data[base + ch] = 0.0;
                }
            }
        } else {
            data[base..].fill(0.0);
            if buf.decode_finished && buf.had_audio {
                // Signal track_ended strictly ONCE per track completion to prevent duplicate skips!
                buf.had_audio = false;
                is_playing.store(false, Ordering::SeqCst);
                track_ended.store(true, Ordering::SeqCst);
            }
            break;
        }
    }

    if frames_consumed > 0 {
        played_frames.fetch_add(frames_consumed, Ordering::Relaxed);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, BufReader, Write};
    use std::net::TcpListener;

    // Two seconds of stereo silence generated with FFmpeg anullsrc at 48 kHz.
    const SILENCE: &[u8] = include_bytes!("../tests/fixtures/silence.m4a");

    fn candidate(url: String, size: Option<u64>) -> AudioStreamCandidate {
        AudioStreamCandidate {
            url,
            user_agent: "test".into(),
            cookie: None,
            origin: None,
            bitrate_kbps: 256,
            itag: 141,
            duration_secs: 2.0,
            content_length: size,
            prefer_chunked: true,
            is_default: true,
        }
    }

    fn server(responses: Vec<Vec<u8>>) -> (String, std::thread::JoinHandle<Vec<String>>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/audio", listener.local_addr().unwrap());
        let task = std::thread::spawn(move || {
            let mut ranges = Vec::new();
            for response in responses {
                let (mut stream, _) = listener.accept().unwrap();
                for line in BufReader::new(&stream).lines() {
                    let line = line.unwrap().to_ascii_lowercase();
                    if line.is_empty() {
                        break;
                    }
                    if let Some(value) = line.strip_prefix("range: ") {
                        ranges.push(value.to_string());
                    }
                }
                let _ = stream.write_all(&response);
            }
            ranges
        });
        (url, task)
    }

    fn partial(first: usize, end_exclusive: usize) -> Vec<u8> {
        let mut bytes = format!(
            "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {}-{}/{}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
            first, end_exclusive - 1, SILENCE.len(), end_exclusive - first
        ).into_bytes();
        bytes.extend_from_slice(&SILENCE[first..end_exclusive]);
        bytes
    }

    async fn read(url: String, size: Option<u64>) -> Result<Vec<u8>, String> {
        download_candidate(
            &Client::builder().no_proxy().build().unwrap(),
            &candidate(url, size),
            1,
            &Arc::new(AtomicU64::new(1)),
            MAX_PRELOAD_BYTES,
        )
        .await
    }

    #[tokio::test]
    async fn interrupted_range_retries_at_correct_offset_and_decodes_aac() {
        let mut interrupted = partial(400, SILENCE.len());
        interrupted.truncate(interrupted.len() - 100);
        let (url, task) = server(vec![
            partial(0, 400),
            interrupted,
            partial(400, SILENCE.len()),
        ]);
        let bytes = read(url, None).await.unwrap();
        assert_eq!(bytes, SILENCE);
        let ranges = task.join().unwrap();
        assert_eq!(ranges[0], "bytes=0-1048575");
        assert_eq!(ranges[1], format!("bytes=400-{}", SILENCE.len() - 1));
        assert_eq!(ranges[2], ranges[1]);
        assert!(decode_mp4_to_pcm_test(bytes).unwrap() >= 2 * 48_000 * 2);
    }

    #[tokio::test]
    async fn rejects_repeated_ranges_oversized_files_and_mismatched_totals() {
        let (url, task) = server(vec![partial(0, 400), partial(0, 400)]);
        assert!(read(url, None).await.unwrap_err().contains("Mismatched"));
        assert_eq!(task.join().unwrap().len(), 2);
        let (url, _) = server(vec![partial(0, 400)]);
        assert!(read(url, Some(1000))
            .await
            .unwrap_err()
            .contains("Mismatched"));
        let over = MAX_PRELOAD_BYTES as u64 + 1;
        assert!(read(String::new(), Some(over))
            .await
            .unwrap_err()
            .contains("maximum size"));
    }

    #[tokio::test]
    async fn accepts_full_response_but_does_not_retry_forbidden_or_log_url() {
        let mut body = format!(
            "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
            SILENCE.len()
        )
        .into_bytes();
        body.extend_from_slice(SILENCE);
        let (url, _) = server(vec![body]);
        assert_eq!(
            read(url, Some(SILENCE.len() as u64)).await.unwrap(),
            SILENCE
        );
        let (url, _) = server(vec![
            b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n".to_vec()
        ]);
        let error = read(format!("{url}?test=private"), None).await.unwrap_err();
        assert!(error.contains("403"));
        assert!(!error.contains("private"));
    }

    #[test]
    fn oversized_preferred_stream_does_not_poison_preload_with_lower_tier() {
        let large = candidate(String::new(), Some(MAX_PRELOAD_BYTES as u64 + 1));
        let mut small = candidate(String::new(), Some(1024));
        small.itag = 140;
        small.bitrate_kbps = 128;
        assert!(preferred_preload(&[large, small]).is_none());
    }

    #[cfg(windows)]
    #[test]
    fn silent_wasapi_play_pause_seek_resume_and_end() {
        if cpal::default_host().default_output_device().is_none() {
            eprintln!("WASAPI smoke test requires a default output device");
            return;
        }
        let rt = tokio::runtime::Runtime::new().unwrap();
        struct StopOnDrop(AudioEngine);
        impl Drop for StopOnDrop {
            fn drop(&mut self) {
                self.0.stop();
            }
        }
        let engine = AudioEngine::new();
        let _guard = StopOnDrop(engine.clone());
        let generation = engine.begin_loading(2.0);
        let decoder = engine.clone();
        let task =
            rt.spawn(async move { decoder.decode(generation, SILENCE.to_vec(), 128, 2.0).await });
        let wait_for = |predicate: fn(&PlaybackSnapshot) -> bool| {
            let started = std::time::Instant::now();
            loop {
                let state = engine.snapshot();
                if predicate(&state) {
                    return state;
                }
                assert!(
                    state.error.is_none() && started.elapsed().as_secs() < 6,
                    "{state:?}"
                );
                std::thread::sleep(Duration::from_millis(20));
            }
        };
        wait_for(|s| s.status == "playing" && s.position_secs >= 0.1);
        engine.pause();
        assert_eq!(engine.snapshot().status, "paused");
        engine.seek(1.2);
        engine.play(&rt);
        let resumed = wait_for(|s| s.status == "playing" && s.position_secs > 1.25);
        assert_eq!(resumed.bitrate_kbps, 128);
        wait_for(|s| s.track_ended);
        assert!(!engine.snapshot().track_ended);
        engine.play(&rt);
        wait_for(|s| s.status == "playing" && s.position_secs > 0.05 && s.position_secs < 1.0);
        engine.stop();
        rt.block_on(task).unwrap().unwrap();
        println!("WASAPI silent playback, pause, seek, resume and single end event verified");
    }

    #[test]
    fn stale_failures_cannot_interrupt_the_next_track_or_restart_after_stop() {
        let engine = AudioEngine::new();
        let old = engine.begin_loading(120.0);
        let active = engine.begin_loading(180.0);
        engine.seek(42.5);
        engine.set_error(old, "stale".into());
        let state = engine.snapshot();
        assert_eq!(state.status, "loading");
        assert_eq!(state.position_secs, 42.5);
        assert_eq!(state.duration_secs, 180.0);
        engine.stop();
        engine.set_error(active, "cancelled".into());
        assert_eq!(engine.snapshot().status, "stopped");
    }
}
