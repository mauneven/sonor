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
use symphonia::core::codecs::{CODEC_TYPE_AAC, CODEC_TYPE_NULL, DecoderOptions};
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
                                            let _ = reply.send(Err(format!("Audio start error: {e}")));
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

pub struct AudioEngine {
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
            buf.ring.shrink_to_fit();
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

    pub fn set_error(&self, track_gen: u64, err: String) {
        if self.generation.load(Ordering::SeqCst) != track_gen {
            return;
        }
        self.is_playing.store(false, Ordering::SeqCst);
        if let Ok(mut m) = self.meta.lock() {
            m.status = "error".into();
            m.error = Some(err);
        }
    }

    /// Tries each candidate stream in priority order (e.g. Premium 256k -> 128k -> guaranteed ANDROID itag 18).
    /// If any adaptive stream returns 403, silently falls back to the next working candidate!
    pub fn load_candidates_async(
        &self,
        rt: &tokio::runtime::Runtime,
        client: Client,
        video_id: String,
        quality: String,
        session: Option<AccountSession>,
        candidates: Vec<AudioStreamCandidate>,
        track_gen: u64,
    ) {
        if self.generation.load(Ordering::SeqCst) != track_gen {
            return;
        }

        let pcm = self.pcm.clone();
        let played_frames = self.played_frames.clone();
        let meta = self.meta.clone();
        let is_playing = self.is_playing.clone();
        let user_paused = self.user_paused.clone();
        let generation = self.generation.clone();
        let duration_ms = self.duration_ms.clone();
        let output_sample_rate = self.output_sample_rate.clone();
        let seek_target_ms = self.seek_target_ms.clone();
        let wake_signal = self.wake_signal.clone();
        let controller = self.controller.clone();

        rt.spawn(async move {
            let mut last_err = "Failed to play audio".to_string();

            if let Err(e) = controller.ensure_ready() {
                if generation.load(Ordering::SeqCst) == track_gen {
                    is_playing.store(false, Ordering::SeqCst);
                    if let Ok(mut m) = meta.lock() {
                        m.status = "error".into();
                        m.error = Some(e);
                    }
                }
                return;
            }

            let mut attempt_queue = candidates;
            let mut did_recovery_refresh = false;

            loop {
                for cand in attempt_queue {
                    if generation.load(Ordering::SeqCst) != track_gen {
                        return;
                    }

                    let downloaded =
                        download_candidate(&client, &cand, track_gen, &generation, MAX_DOWNLOAD_BYTES)
                            .await;
                    let bytes = match downloaded {
                        Ok(b) if b.len() > 8192 => b,
                        Ok(_) => {
                            last_err = "Empty audio stream".into();
                            continue;
                        }
                        Err(e) => {
                            last_err = e;
                            continue;
                        }
                    };

                    if generation.load(Ordering::SeqCst) != track_gen {
                        return;
                    }

                    if cand.duration_secs.is_finite() && cand.duration_secs > 0.0 {
                        duration_ms
                            .store((cand.duration_secs * 1000.0) as u64, Ordering::Relaxed);
                    }
                    if let Ok(mut m) = meta.lock() {
                        if generation.load(Ordering::SeqCst) != track_gen {
                            return;
                        }
                        m.bitrate_kbps = cand.bitrate_kbps;
                        m.error = None;
                    }

                    let pcm_c = pcm.clone();
                    let played_c = played_frames.clone();
                    let meta_c = meta.clone();
                    let is_playing_c = is_playing.clone();
                    let user_paused_c = user_paused.clone();
                    let gen_c = generation.clone();
                    let dur_c = duration_ms.clone();
                    let rate_c = output_sample_rate.clone();
                    let seek_c = seek_target_ms.clone();
                    let wake_c = wake_signal.clone();
                    let ctrl_c = controller.clone();

                    let decode_res = tokio::task::spawn_blocking(move || {
                        decode_mp4_audio_track(
                            bytes,
                            track_gen,
                            gen_c,
                            pcm_c,
                            played_c,
                            meta_c,
                            is_playing_c,
                            user_paused_c,
                            dur_c,
                            rate_c,
                            seek_c,
                            wake_c,
                            ctrl_c,
                        )
                    })
                    .await;

                    match decode_res {
                        Ok(Ok(())) => return, // Success!
                        Ok(Err(e)) => {
                            last_err = e;
                            // Only clear partial ring if we are still the active generation!
                            if generation.load(Ordering::SeqCst) != track_gen {
                                return;
                            }
                            played_frames.store(0, Ordering::SeqCst);
                            if let Ok(mut buf) = pcm.lock() {
                                if generation.load(Ordering::SeqCst) == track_gen {
                                    buf.ring.clear();
                                    buf.decode_finished = false;
                                    buf.had_audio = false;
                                }
                            }
                        }
                        Err(e) => {
                            last_err = format!("Decoding error: {e}");
                        }
                    }
                }

                // Automatic one-shot recovery: if all initial candidates failed (e.g. stale visitorData -> 403),
                // refresh anonymous visitorData and try fresh VISIONOS + ANDROID candidates once!
                if !did_recovery_refresh && generation.load(Ordering::SeqCst) == track_gen {
                    did_recovery_refresh = true;
                    if let Ok(fresh) = crate::innertube::get_audio_candidates_fresh(
                        &client,
                        &video_id,
                        &quality,
                        session.as_ref(),
                    )
                    .await
                    {
                        if !fresh.is_empty() && generation.load(Ordering::SeqCst) == track_gen {
                            attempt_queue = fresh;
                            continue;
                        }
                    }
                }
                break;
            }

            // All candidates failed
            if generation.load(Ordering::SeqCst) == track_gen {
                is_playing.store(false, Ordering::SeqCst);
                if let Ok(mut m) = meta.lock() {
                    m.status = "error".into();
                    m.error = Some(last_err);
                }
            }
        });
    }

    pub fn has_preloaded(&self, video_id: &str, quality: &str) -> bool {
        self.preload
            .lock()
            .ok()
            .and_then(|g| g.as_ref().map(|p| p.video_id == video_id && p.quality == quality))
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
        if matches { g.take() } else { None }
    }

    pub fn clear_preload(&self) {
        self.preload_gen.fetch_add(1, Ordering::SeqCst);
        if let Ok(mut g) = self.preload.lock() {
            *g = None;
        }
    }

    /// Cancels any previous preload and begins downloading the next queued track into volatile RAM only (0 disk writes).
    pub fn begin_preload_generation(&self) -> u64 {
        self.preload_gen.fetch_add(1, Ordering::SeqCst) + 1
    }

    pub fn preload_candidates_async(
        &self,
        rt: &tokio::runtime::Runtime,
        client: Client,
        video_id: String,
        quality: String,
        candidates: Vec<AudioStreamCandidate>,
        pgen: u64,
    ) {
        if self.preload_gen.load(Ordering::SeqCst) != pgen || self.has_preloaded(&video_id, &quality) {
            return;
        }

        let preload = self.preload.clone();
        let preload_gen = self.preload_gen.clone();

        rt.spawn(async move {
            for cand in candidates {
                if preload_gen.load(Ordering::SeqCst) != pgen {
                    return;
                }
                if cand.content_length.unwrap_or(0) as usize > MAX_PRELOAD_BYTES {
                    continue;
                }
                match download_candidate(&client, &cand, pgen, &preload_gen, MAX_PRELOAD_BYTES)
                    .await
                {
                    Ok(bytes) if bytes.len() > 8192 && bytes.len() <= MAX_PRELOAD_BYTES => {
                        if let Ok(mut g) = preload.lock() {
                            // Re-check generation inside lock to prevent TOCTOU race with clear_preload()
                            if preload_gen.load(Ordering::SeqCst) != pgen {
                                return;
                            }
                            *g = Some(PreloadedAudio {
                                video_id,
                                quality,
                                bytes,
                                bitrate_kbps: cand.bitrate_kbps,
                                itag: cand.itag,
                                duration_secs: cand.duration_secs,
                            });
                        }
                        return;
                    }
                    _ => continue,
                }
            }
        });
    }

    /// Decodes an already RAM-preloaded track directly into the WASAPI PCM ring with zero network latency!
    pub fn load_preloaded_async(
        &self,
        rt: &tokio::runtime::Runtime,
        preloaded: PreloadedAudio,
        track_gen: u64,
    ) {
        if self.generation.load(Ordering::SeqCst) != track_gen {
            return;
        }
        if preloaded.duration_secs.is_finite() && preloaded.duration_secs > 0.0 {
            self.duration_ms
                .store((preloaded.duration_secs * 1000.0) as u64, Ordering::Relaxed);
        }
        if let Ok(mut m) = self.meta.lock() {
            if self.generation.load(Ordering::SeqCst) != track_gen {
                return;
            }
            m.bitrate_kbps = preloaded.bitrate_kbps;
            m.error = None;
        }

        let pcm = self.pcm.clone();
        let played_frames = self.played_frames.clone();
        let meta = self.meta.clone();
        let is_playing = self.is_playing.clone();
        let user_paused = self.user_paused.clone();
        let generation = self.generation.clone();
        let duration_ms = self.duration_ms.clone();
        let output_sample_rate = self.output_sample_rate.clone();
        let seek_target_ms = self.seek_target_ms.clone();
        let wake_signal = self.wake_signal.clone();
        let controller = self.controller.clone();

        rt.spawn(async move {
            if let Err(e) = controller.ensure_ready() {
                if generation.load(Ordering::SeqCst) == track_gen {
                    is_playing.store(false, Ordering::SeqCst);
                    if let Ok(mut m) = meta.lock() {
                        m.status = "error".into();
                        m.error = Some(e);
                    }
                }
                return;
            }

            let gen_c = generation.clone();
            let meta_c = meta.clone();
            let is_playing_c = is_playing.clone();
            let user_paused_c = user_paused.clone();
            let rate_c = output_sample_rate.clone();
            let seek_c = seek_target_ms.clone();
            let wake_c = wake_signal.clone();
            let ctrl_c = controller.clone();
            let res = tokio::task::spawn_blocking(move || {
                decode_mp4_audio_track(
                    preloaded.bytes,
                    track_gen,
                    gen_c,
                    pcm,
                    played_frames,
                    meta_c,
                    is_playing_c,
                    user_paused_c,
                    duration_ms,
                    rate_c,
                    seek_c,
                    wake_c,
                    ctrl_c,
                )
            })
            .await;

            if generation.load(Ordering::SeqCst) == track_gen {
                match res {
                    Ok(Ok(())) => {}
                    Ok(Err(e)) => {
                        is_playing.store(false, Ordering::SeqCst);
                        if let Ok(mut m) = meta.lock() {
                            m.status = "error".into();
                            m.error = Some(e);
                        }
                    }
                    Err(e) => {
                        is_playing.store(false, Ordering::SeqCst);
                        if let Ok(mut m) = meta.lock() {
                            m.status = "error".into();
                            m.error = Some(format!("Preload decoding error: {e}"));
                        }
                    }
                }
            }
        });
    }

    pub fn play(&self) {
        self.user_paused.store(false, Ordering::SeqCst);
        let can_resume = self
            .meta
            .lock()
            .map(|m| m.status == "paused" || m.status == "playing")
            .unwrap_or(false);
        if !can_resume {
            // If currently "loading", clearing user_paused ensures it auto-starts once buffered.
            // Never transition "stopped" (empty buffer) into "playing".
            self.notify_decoder();
            return;
        }

        match self.controller.start() {
            Ok(_) => {
                self.is_playing.store(true, Ordering::SeqCst);
                if let Ok(mut m) = self.meta.lock() {
                    if m.status == "paused" {
                        m.status = "playing".into();
                    }
                }
                self.notify_decoder();
            }
            Err(e) => {
                self.is_playing.store(false, Ordering::SeqCst);
                if let Ok(mut m) = self.meta.lock() {
                    m.status = "error".into();
                    m.error = Some(e);
                }
            }
        }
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

        self.track_ended.store(false, Ordering::SeqCst);
        self.played_frames.store(target_frame, Ordering::SeqCst);
        if let Ok(mut buf) = self.pcm.lock() {
            buf.ring.clear();
            buf.decode_finished = false;
        }
        self.seek_target_ms.store(target_ms, Ordering::SeqCst);
        self.notify_decoder();
    }

    pub fn snapshot(&self) -> PlaybackSnapshot {
        let gen_before = self.generation.load(Ordering::SeqCst);

        // Automatically recover if WASAPI reported a device disconnect/switch while playing
        if self.controller.is_broken() && self.is_playing.load(Ordering::Relaxed) {
            let _ = self.controller.start();
        }

        let sample_rate = self.output_sample_rate.load(Ordering::Relaxed).max(1) as f64;
        let pos = self.played_frames.load(Ordering::Relaxed) as f64 / sample_rate;
        let duration_secs = self.duration_ms.load(Ordering::Relaxed) as f64 / 1000.0;

        let track_ended = self.track_ended.swap(false, Ordering::SeqCst);
        let same_gen = self.generation.load(Ordering::SeqCst) == gen_before;
        if track_ended && same_gen {
            self.controller.pause();
        }
        let playing_flag = self.is_playing.load(Ordering::Relaxed);
        let m = self
            .meta
            .lock()
            .map(|mut g| {
                if same_gen && (track_ended || !playing_flag) && g.status == "playing" {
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

pub(crate) async fn download_candidate(
    client: &Client,
    cand: &AudioStreamCandidate,
    track_gen: u64,
    generation: &Arc<AtomicU64>,
    max_bytes: usize,
) -> Result<Vec<u8>, String> {
    if cand.prefer_chunked {
        let chunk_size: u64 = 1_048_576; // 1 MB Range chunks -> proven zero-403 on YouTube CDN
        if let Some(total) = cand.content_length {
            if total > 0 && (total as usize) <= max_bytes {
                let mut out = Vec::with_capacity(total as usize);
                let mut start: u64 = 0;
                while start < total {
                    if generation.load(Ordering::SeqCst) != track_gen {
                        return Err("cancelled".into());
                    }
                    let end = (start + chunk_size - 1).min(total - 1);
                    let mut req = client
                        .get(&cand.url)
                        .header("User-Agent", &cand.user_agent)
                        .header("Range", format!("bytes={start}-{end}"));
                    if let Some(ref c) = cand.cookie {
                        req = req.header("Cookie", c);
                    }
                    if let Some(ref o) = cand.origin {
                        req = req.header("Origin", o).header("Referer", format!("{o}/"));
                    }
                    let resp = req.send().await.map_err(|e| format!("Network error: {e}"))?;
                    let status = resp.status();
                    if !status.is_success() {
                        return Err(format!("HTTP {status}"));
                    }
                    let chunk = resp.bytes().await.map_err(|e| format!("Bytes error: {e}"))?;
                    if chunk.is_empty() {
                        return Err("Truncated audio stream chunk".into());
                    }
                    if status == reqwest::StatusCode::OK && start == 0 {
                        // Server ignored Range and returned the full object at once
                        if chunk.len() > max_bytes {
                            return Err("Audio stream exceeds maximum size".into());
                        }
                        return Ok(chunk.to_vec());
                    }
                    out.extend_from_slice(&chunk);
                    if out.len() > max_bytes {
                        return Err("Audio stream exceeds maximum size".into());
                    }
                    start += chunk.len() as u64;
                }
                return Ok(out);
            }
        } else {
            let cap = max_bytes.min(40_000_000);
            let mut out = Vec::new();
            let mut start: u64 = 0;
            while out.len() < cap {
                if generation.load(Ordering::SeqCst) != track_gen {
                    return Err("cancelled".into());
                }
                let end = start + chunk_size - 1;
                let mut req = client
                    .get(&cand.url)
                    .header("User-Agent", &cand.user_agent)
                    .header("Range", format!("bytes={start}-{end}"));
                if let Some(ref c) = cand.cookie {
                    req = req.header("Cookie", c);
                }
                if let Some(ref o) = cand.origin {
                    req = req.header("Origin", o).header("Referer", format!("{o}/"));
                }
                let resp = req.send().await.map_err(|e| format!("Network error: {e}"))?;
                let status = resp.status();
                if status.as_u16() == 416 {
                    break;
                }
                if !status.is_success() {
                    return Err(format!("HTTP {status}"));
                }
                let chunk = resp.bytes().await.map_err(|e| format!("Bytes error: {e}"))?;
                let got = chunk.len() as u64;
                if got == 0 {
                    break;
                }
                if status == reqwest::StatusCode::OK && start == 0 {
                    // Server ignored Range and returned the complete stream
                    if chunk.len() > cap {
                        return Err("Audio stream exceeds maximum size".into());
                    }
                    return Ok(chunk.to_vec());
                }
                if out.len().saturating_add(chunk.len()) > cap {
                    return Err("Audio stream exceeds maximum size".into());
                }
                out.extend_from_slice(&chunk);
                start += got;
                if got < chunk_size {
                    break;
                }
            }
            return Ok(out);
        }
    }

    let mut req = client
        .get(&cand.url)
        .header("User-Agent", &cand.user_agent);
    if let Some(ref c) = cand.cookie {
        req = req.header("Cookie", c);
    }
    if let Some(ref o) = cand.origin {
        req = req.header("Origin", o).header("Referer", format!("{o}/"));
    }

    let mut resp = req
        .send()
        .await
        .map_err(|e| format!("Audio download error: {e}"))?;
    if !resp.status().is_success() {
        return Err(format!("HTTP {}", resp.status()));
    }
    if let Some(cl) = resp.content_length() {
        if cl as usize > max_bytes {
            return Err("Audio stream exceeds maximum size".into());
        }
    }
    let initial_cap = resp
        .content_length()
        .map(|n| (n as usize).min(max_bytes))
        .unwrap_or(64 * 1024);
    let mut out = Vec::with_capacity(initial_cap);
    while let Some(chunk) = resp
        .chunk()
        .await
        .map_err(|e| format!("Stream read error: {e}"))?
    {
        if generation.load(Ordering::SeqCst) != track_gen {
            return Err("cancelled".into());
        }
        if out.len().saturating_add(chunk.len()) > max_bytes {
            return Err("Audio stream exceeds maximum size".into());
        }
        out.extend_from_slice(&chunk);
    }
    Ok(out)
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
            tracks
                .iter()
                .find(|t| t.codec_params.codec != CODEC_TYPE_NULL && t.codec_params.channels.is_some())
        })
        .or_else(|| tracks.iter().find(|t| t.codec_params.codec != CODEC_TYPE_NULL))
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
    let track =
        find_audio_track(format.tracks()).ok_or("No AAC audio track found in stream")?;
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
            buf.ring.reserve(desired_cap - cur_cap);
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
            is_playing.store(false, Ordering::SeqCst);
            if let Ok(mut m) = meta.lock() {
                if generation.load(Ordering::SeqCst) == track_gen {
                    m.status = "paused".into();
                }
            }
            return Ok(());
        }
        controller.start()?;
        if generation.load(Ordering::SeqCst) != track_gen {
            return Ok(());
        }
        is_playing.store(true, Ordering::SeqCst);
        if let Ok(mut m) = meta.lock() {
            if generation.load(Ordering::SeqCst) == track_gen {
                m.status = "playing".into();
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
        let req_seek = seek_target_ms.swap(NO_PENDING_SEEK, Ordering::SeqCst);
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
                    played_frames.store(target_frame, Ordering::SeqCst);
                    if let Ok(mut buf) = pcm.lock() {
                        buf.ring.clear();
                        buf.decode_finished = false;
                    }
                }
                Err(_) => {
                    // Restore decode_finished so a failed seek after EOF never hangs permanently
                    if let Ok(mut buf) = pcm.lock() {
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
                    let _ = cvar.wait_timeout(seq_guard, Duration::from_millis(40));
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
                    if !pending_batch.is_empty()
                        && seek_target_ms.load(Ordering::SeqCst) == NO_PENDING_SEEK
                    {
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
            Err(e) => {
                let has_audio = if let Ok(mut buf) = pcm.lock() {
                    if !pending_batch.is_empty()
                        && seek_target_ms.load(Ordering::SeqCst) == NO_PENDING_SEEK
                    {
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
                        return Err(format!("Demux error before playback started: {e}"));
                    }
                }
                reached_eof = true;
                continue;
            }
        };

        if packet.track_id() != track_id {
            continue;
        }

        let decoded = match decoder.decode(&packet) {
            Ok(d) => d,
            Err(SymphoniaError::DecodeError(_)) => continue,
            Err(e) => {
                let has_audio = if let Ok(mut buf) = pcm.lock() {
                    if !pending_batch.is_empty()
                        && seek_target_ms.load(Ordering::SeqCst) == NO_PENDING_SEEK
                    {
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
                        return Err(format!("Decode error before playback started: {e}"));
                    }
                }
                reached_eof = true;
                continue;
            }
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
