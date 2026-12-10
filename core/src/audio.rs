use crate::models::{AudioStreamCandidate, PlaybackSnapshot};
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::{SampleFormat, Stream, StreamConfig};
use reqwest::Client;
use std::collections::VecDeque;
use std::io::Cursor;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::time::Duration;
use symphonia::core::audio::SampleBuffer;
use symphonia::core::codecs::{CODEC_TYPE_AAC, CODEC_TYPE_NULL, DecoderOptions};
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::{FormatOptions, SeekMode, SeekTo};
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;
use symphonia::core::units::Time;

const MAX_PRELOAD_BYTES: usize = 10 * 1024 * 1024; // 10 MB volatile RAM cap per preloaded track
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
    played_frames: u64,
    decode_finished: bool,
    had_audio: bool,
}

#[derive(Clone, Debug)]
struct MetaStatus {
    status: String,
    bitrate_kbps: u32,
    error: Option<String>,
}

struct SendStream(Stream);
unsafe impl Send for SendStream {}

pub struct AudioEngine {
    pcm: Arc<Mutex<PcmBuffer>>,
    meta: Arc<Mutex<MetaStatus>>,
    preload: Arc<Mutex<Option<PreloadedAudio>>>,
    preload_gen: Arc<AtomicU64>,
    is_playing: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
    generation: Arc<AtomicU64>,
    duration_ms: Arc<AtomicU64>,
    output_sample_rate: Arc<AtomicU32>,
    seek_target_ms: Arc<AtomicU64>,
    wake_signal: Arc<(Mutex<()>, Condvar)>,
    stream: Arc<Mutex<Option<SendStream>>>,
}

unsafe impl Send for AudioEngine {}
unsafe impl Sync for AudioEngine {}

impl AudioEngine {
    /// Zero-cost constructor: defers WASAPI/CPAL device initialization until native audio playback actually starts!
    /// Saves startup latency, avoids opening WASAPI when idle or using Premium Web Audio, and keeps idle CPU at 0.0%.
    pub fn new() -> Self {
        Self {
            pcm: Arc::new(Mutex::new(PcmBuffer {
                ring: VecDeque::new(),
                played_frames: 0,
                decode_finished: false,
                had_audio: false,
            })),
            meta: Arc::new(Mutex::new(MetaStatus {
                status: "stopped".into(),
                bitrate_kbps: 0,
                error: None,
            })),
            preload: Arc::new(Mutex::new(None)),
            preload_gen: Arc::new(AtomicU64::new(0)),
            is_playing: Arc::new(AtomicBool::new(false)),
            track_ended: Arc::new(AtomicBool::new(false)),
            volume_bits: Arc::new(AtomicU32::new(0.85_f32.to_bits())),
            generation: Arc::new(AtomicU64::new(0)),
            duration_ms: Arc::new(AtomicU64::new(0)),
            output_sample_rate: Arc::new(AtomicU32::new(48_000)),
            seek_target_ms: Arc::new(AtomicU64::new(NO_PENDING_SEEK)),
            wake_signal: Arc::new((Mutex::new(()), Condvar::new())),
            stream: Arc::new(Mutex::new(None)),
        }
    }

    fn notify_decoder(&self) {
        let (lock, cvar) = &*self.wake_signal;
        if let Ok(_g) = lock.lock() {
            cvar.notify_all();
        }
    }

    fn ensure_stream_ready_static(
        stream_slot: &Arc<Mutex<Option<SendStream>>>,
        output_sample_rate: &Arc<AtomicU32>,
        pcm: &Arc<Mutex<PcmBuffer>>,
        is_playing: &Arc<AtomicBool>,
        track_ended: &Arc<AtomicBool>,
        volume_bits: &Arc<AtomicU32>,
    ) -> Result<u32, String> {
        let mut guard = stream_slot
            .lock()
            .map_err(|_| "Audio device lock poisoned".to_string())?;
        if guard.is_some() {
            return Ok(output_sample_rate.load(Ordering::Relaxed));
        }
        let (stream, sample_rate) = init_cpal_stream(
            pcm.clone(),
            is_playing.clone(),
            track_ended.clone(),
            volume_bits.clone(),
        )?;
        output_sample_rate.store(sample_rate, Ordering::Relaxed);
        *guard = Some(SendStream(stream));
        Ok(sample_rate)
    }

    fn start_stream_static(
        stream_slot: &Arc<Mutex<Option<SendStream>>>,
        output_sample_rate: &Arc<AtomicU32>,
        pcm: &Arc<Mutex<PcmBuffer>>,
        is_playing: &Arc<AtomicBool>,
        track_ended: &Arc<AtomicBool>,
        volume_bits: &Arc<AtomicU32>,
    ) {
        if let Ok(mut guard) = stream_slot.lock() {
            let needs_rebuild = match guard.as_ref() {
                Some(s) => s.0.play().is_err(),
                None => true,
            };
            if needs_rebuild {
                *guard = None;
                if let Ok((stream, sample_rate)) = init_cpal_stream(
                    pcm.clone(),
                    is_playing.clone(),
                    track_ended.clone(),
                    volume_bits.clone(),
                ) {
                    output_sample_rate.store(sample_rate, Ordering::Relaxed);
                    let _ = stream.play();
                    *guard = Some(SendStream(stream));
                }
            }
        }
    }

    fn pause_stream_static(stream_slot: &Arc<Mutex<Option<SendStream>>>) {
        if let Ok(guard) = stream_slot.lock() {
            if let Some(ref s) = *guard {
                let _ = s.0.pause();
            }
        }
    }

    fn drop_stream_static(stream_slot: &Arc<Mutex<Option<SendStream>>>) {
        if let Ok(mut guard) = stream_slot.lock() {
            if let Some(s) = guard.take() {
                let _ = s.0.pause();
                drop(s);
            }
        }
    }

    pub fn begin_loading(&self, duration_hint_secs: f64) -> u64 {
        let gen = self.generation.fetch_add(1, Ordering::SeqCst) + 1;
        self.is_playing.store(false, Ordering::SeqCst);
        self.track_ended.store(false, Ordering::SeqCst);
        self.seek_target_ms.store(NO_PENDING_SEEK, Ordering::SeqCst);
        self.duration_ms
            .store((duration_hint_secs.max(0.0) * 1000.0) as u64, Ordering::SeqCst);
        if let Ok(mut buf) = self.pcm.lock() {
            buf.ring.clear();
            buf.ring.shrink_to_fit();
            buf.played_frames = 0;
            buf.decode_finished = false;
            buf.had_audio = false;
        }
        if let Ok(mut m) = self.meta.lock() {
            m.status = "loading".into();
            m.error = None;
            m.bitrate_kbps = 0;
        }
        self.notify_decoder();
        gen
    }

    pub fn set_error(&self, gen: u64, err: String) {
        if self.generation.load(Ordering::SeqCst) != gen {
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
        candidates: Vec<AudioStreamCandidate>,
        gen: u64,
    ) {
        if self.generation.load(Ordering::SeqCst) != gen {
            return;
        }

        let pcm = self.pcm.clone();
        let meta = self.meta.clone();
        let is_playing = self.is_playing.clone();
        let track_ended = self.track_ended.clone();
        let volume_bits = self.volume_bits.clone();
        let generation = self.generation.clone();
        let duration_ms = self.duration_ms.clone();
        let output_sample_rate = self.output_sample_rate.clone();
        let seek_target_ms = self.seek_target_ms.clone();
        let wake_signal = self.wake_signal.clone();
        let stream_slot = self.stream.clone();

        rt.spawn(async move {
            let mut last_err = "Failed to play audio".to_string();

            let target_rate = match Self::ensure_stream_ready_static(
                &stream_slot,
                &output_sample_rate,
                &pcm,
                &is_playing,
                &track_ended,
                &volume_bits,
            ) {
                Ok(rate) => rate,
                Err(e) => {
                    if generation.load(Ordering::SeqCst) == gen {
                        is_playing.store(false, Ordering::SeqCst);
                        if let Ok(mut m) = meta.lock() {
                            m.status = "error".into();
                            m.error = Some(e);
                        }
                    }
                    return;
                }
            };

            for cand in candidates {
                if generation.load(Ordering::SeqCst) != gen {
                    return;
                }

                let downloaded = download_candidate(&client, &cand, gen, &generation).await;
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

                if generation.load(Ordering::SeqCst) != gen {
                    return;
                }

                if cand.duration_secs > 0.0 {
                    duration_ms
                        .store((cand.duration_secs * 1000.0) as u64, Ordering::Relaxed);
                }
                if let Ok(mut m) = meta.lock() {
                    m.bitrate_kbps = cand.bitrate_kbps;
                    m.error = None;
                }

                let pcm_c = pcm.clone();
                let meta_c = meta.clone();
                let is_playing_c = is_playing.clone();
                let track_ended_c = track_ended.clone();
                let volume_bits_c = volume_bits.clone();
                let gen_c = generation.clone();
                let dur_c = duration_ms.clone();
                let rate_c = output_sample_rate.clone();
                let seek_c = seek_target_ms.clone();
                let wake_c = wake_signal.clone();
                let stream_c = stream_slot.clone();

                let decode_res = tokio::task::spawn_blocking(move || {
                    decode_mp4_audio_track(
                        bytes,
                        target_rate,
                        gen,
                        gen_c,
                        pcm_c,
                        meta_c,
                        is_playing_c,
                        track_ended_c,
                        volume_bits_c,
                        dur_c,
                        rate_c,
                        seek_c,
                        wake_c,
                        stream_c,
                    )
                })
                .await;

                match decode_res {
                    Ok(Ok(())) => return, // Success!
                    Ok(Err(e)) => {
                        last_err = e;
                        // Clear partial ring before trying next candidate
                        if let Ok(mut buf) = pcm.lock() {
                            buf.ring.clear();
                            buf.played_frames = 0;
                            buf.decode_finished = false;
                            buf.had_audio = false;
                        }
                    }
                    Err(e) => {
                        last_err = format!("Decoding error: {e}");
                    }
                }
            }

            // All candidates failed
            if generation.load(Ordering::SeqCst) == gen {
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
                match download_candidate(&client, &cand, pgen, &preload_gen).await {
                    Ok(bytes) if bytes.len() > 8192 && bytes.len() <= MAX_PRELOAD_BYTES => {
                        if preload_gen.load(Ordering::SeqCst) != pgen {
                            return;
                        }
                        if let Ok(mut g) = preload.lock() {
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
        gen: u64,
    ) {
        if self.generation.load(Ordering::SeqCst) != gen {
            return;
        }
        if preloaded.duration_secs > 0.0 {
            self.duration_ms
                .store((preloaded.duration_secs * 1000.0) as u64, Ordering::Relaxed);
        }
        if let Ok(mut m) = self.meta.lock() {
            m.bitrate_kbps = preloaded.bitrate_kbps;
            m.error = None;
        }

        let pcm = self.pcm.clone();
        let meta = self.meta.clone();
        let is_playing = self.is_playing.clone();
        let track_ended = self.track_ended.clone();
        let volume_bits = self.volume_bits.clone();
        let generation = self.generation.clone();
        let duration_ms = self.duration_ms.clone();
        let output_sample_rate = self.output_sample_rate.clone();
        let seek_target_ms = self.seek_target_ms.clone();
        let wake_signal = self.wake_signal.clone();
        let stream_slot = self.stream.clone();

        rt.spawn(async move {
            let target_rate = match Self::ensure_stream_ready_static(
                &stream_slot,
                &output_sample_rate,
                &pcm,
                &is_playing,
                &track_ended,
                &volume_bits,
            ) {
                Ok(rate) => rate,
                Err(e) => {
                    if generation.load(Ordering::SeqCst) == gen {
                        is_playing.store(false, Ordering::SeqCst);
                        if let Ok(mut m) = meta.lock() {
                            m.status = "error".into();
                            m.error = Some(e);
                        }
                    }
                    return;
                }
            };

            let gen_c = generation.clone();
            let meta_c = meta.clone();
            let is_playing_c = is_playing.clone();
            let track_ended_c = track_ended.clone();
            let volume_bits_c = volume_bits.clone();
            let rate_c = output_sample_rate.clone();
            let seek_c = seek_target_ms.clone();
            let wake_c = wake_signal.clone();
            let stream_c = stream_slot.clone();
            let res = tokio::task::spawn_blocking(move || {
                decode_mp4_audio_track(
                    preloaded.bytes,
                    target_rate,
                    gen,
                    gen_c,
                    pcm,
                    meta_c,
                    is_playing_c,
                    track_ended_c,
                    volume_bits_c,
                    duration_ms,
                    rate_c,
                    seek_c,
                    wake_c,
                    stream_c,
                )
            })
            .await;

            if generation.load(Ordering::SeqCst) == gen {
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
        let _ = Self::ensure_stream_ready_static(
            &self.stream,
            &self.output_sample_rate,
            &self.pcm,
            &self.is_playing,
            &self.track_ended,
            &self.volume_bits,
        );
        self.is_playing.store(true, Ordering::SeqCst);
        Self::start_stream_static(
            &self.stream,
            &self.output_sample_rate,
            &self.pcm,
            &self.is_playing,
            &self.track_ended,
            &self.volume_bits,
        );
        if let Ok(mut m) = self.meta.lock() {
            if m.status == "paused" || m.status == "stopped" {
                m.status = "playing".into();
            }
        }
        self.notify_decoder();
    }

    pub fn pause(&self) {
        self.is_playing.store(false, Ordering::SeqCst);
        Self::pause_stream_static(&self.stream);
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
        self.track_ended.store(false, Ordering::SeqCst);
        self.seek_target_ms.store(NO_PENDING_SEEK, Ordering::SeqCst);
        Self::drop_stream_static(&self.stream);
        if let Ok(mut buf) = self.pcm.lock() {
            buf.ring.clear();
            buf.ring.shrink_to_fit();
            buf.played_frames = 0;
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
        self.volume_bits
            .store(volume.clamp(0.0, 1.0).to_bits(), Ordering::Relaxed);
    }

    pub fn seek(&self, seconds: f64) {
        let clamped_secs = seconds.max(0.0);
        let sample_rate = self.output_sample_rate.load(Ordering::Relaxed).max(1);
        let target_frame = (clamped_secs * sample_rate as f64) as u64;
        let target_ms = (clamped_secs * 1000.0) as u64;

        self.track_ended.store(false, Ordering::SeqCst);
        if let Ok(mut buf) = self.pcm.lock() {
            buf.ring.clear();
            buf.played_frames = target_frame;
            buf.decode_finished = false;
        }
        self.seek_target_ms.store(target_ms, Ordering::SeqCst);
        self.notify_decoder();
    }

    pub fn snapshot(&self) -> PlaybackSnapshot {
        let sample_rate = self.output_sample_rate.load(Ordering::Relaxed).max(1) as f64;
        let pos = self
            .pcm
            .lock()
            .map(|b| b.played_frames as f64 / sample_rate)
            .unwrap_or(0.0);

        let duration_secs = self.duration_ms.load(Ordering::Relaxed) as f64 / 1000.0;

        let track_ended = self.track_ended.swap(false, Ordering::SeqCst);
        if track_ended {
            Self::pause_stream_static(&self.stream);
        }
        let playing_flag = self.is_playing.load(Ordering::Relaxed);
        let m = self
            .meta
            .lock()
            .map(|mut g| {
                if (track_ended || !playing_flag) && g.status == "playing" {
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
            track_ended,
            bitrate_kbps: m.bitrate_kbps,
            error: m.error,
        }
    }
}

pub(crate) async fn download_candidate(
    client: &Client,
    cand: &AudioStreamCandidate,
    gen: u64,
    generation: &Arc<AtomicU64>,
) -> Result<Vec<u8>, String> {
    if cand.prefer_chunked {
        let chunk_size: u64 = 1_048_576; // 1 MB Range chunks -> ~200-350ms total download, zero 403
        if let Some(total) = cand.content_length {
            if total > 0 && total < 80_000_000 {
                let mut out = Vec::with_capacity(total as usize);
                let mut start: u64 = 0;
                while start < total {
                    if generation.load(Ordering::SeqCst) != gen {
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
                    if !resp.status().is_success() {
                        return Err(format!("HTTP {}", resp.status()));
                    }
                    let chunk = resp.bytes().await.map_err(|e| format!("Bytes error: {e}"))?;
                    if chunk.is_empty() {
                        break;
                    }
                    out.extend_from_slice(&chunk);
                    start += chunk.len() as u64;
                }
                return Ok(out);
            }
        } else {
            let mut out = Vec::new();
            let mut start: u64 = 0;
            while out.len() < 40_000_000 {
                if generation.load(Ordering::SeqCst) != gen {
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
                if resp.status().as_u16() == 416 {
                    break;
                }
                if !resp.status().is_success() {
                    return Err(format!("HTTP {}", resp.status()));
                }
                let chunk = resp.bytes().await.map_err(|e| format!("Bytes error: {e}"))?;
                let got = chunk.len() as u64;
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

    let resp = req
        .send()
        .await
        .map_err(|e| format!("Audio download error: {e}"))?;
    if !resp.status().is_success() {
        return Err(format!("HTTP {}", resp.status()));
    }
    let bytes = resp
        .bytes()
        .await
        .map_err(|e| format!("Stream read error: {e}"))?;
    Ok(bytes.to_vec())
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
    let mut sb: Option<SampleBuffer<f32>> = None;
    for _ in 0..400 {
        let Ok(packet) = format.next_packet() else {
            break;
        };
        if packet.track_id() != track_id {
            continue;
        }
        if let Ok(decoded) = decoder.decode(&packet) {
            let spec = *decoded.spec();
            let buf =
                sb.get_or_insert_with(|| SampleBuffer::<f32>::new(decoded.capacity() as u64, spec));
            buf.copy_interleaved_ref(decoded);
            decoded_samples += buf.samples().len();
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

#[allow(clippy::too_many_arguments)]
fn decode_mp4_audio_track(
    data: Vec<u8>,
    target_rate: u32,
    gen: u64,
    generation: Arc<AtomicU64>,
    pcm: Arc<Mutex<PcmBuffer>>,
    meta: Arc<Mutex<MetaStatus>>,
    is_playing: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
    duration_ms: Arc<AtomicU64>,
    output_sample_rate: Arc<AtomicU32>,
    seek_target_ms: Arc<AtomicU64>,
    wake_signal: Arc<(Mutex<()>, Condvar)>,
    stream_slot: Arc<Mutex<Option<SendStream>>>,
) -> Result<(), String> {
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

    if let (Some(n_frames), Some(sr)) = (codec_params.n_frames, codec_params.sample_rate) {
        if sr > 0 {
            let secs = n_frames as f64 / sr as f64;
            duration_ms.store((secs * 1000.0) as u64, Ordering::Relaxed);
        }
    }

    let mut decoder = symphonia::default::get_codecs()
        .make(&codec_params, &DecoderOptions::default())
        .map_err(|e| format!("Failed to create AAC decoder: {e}"))?;

    // Bounded streaming ring watermarks (~2.0s high watermark = ~768 KB, ~0.16s quick-start threshold!)
    let ring_high_water_samples = (target_rate as usize).saturating_mul(4); // 2.0s stereo samples
    let start_threshold_samples = ((target_rate as usize) / 6).max(4096) * 2; // ~0.16s stereo samples

    let mut started_playback = false;
    let mut reached_eof = false;
    let mut sample_buf: Option<SampleBuffer<f32>> = None;
    let mut pending_batch: Vec<f32> = Vec::with_capacity(target_rate as usize / 2);

    loop {
        if generation.load(Ordering::SeqCst) != gen {
            return Ok(());
        }

        // 1. Handle any instant seek request from the UI / SMTC immediately!
        let req_seek = seek_target_ms.swap(NO_PENDING_SEEK, Ordering::SeqCst);
        if req_seek != NO_PENDING_SEEK {
            let seek_time = Time::new(req_seek / 1000, ((req_seek % 1000) as f64) / 1000.0);
            let seek_ok = format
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
                })
                .is_ok();
            if seek_ok {
                decoder.reset();
                pending_batch.clear();
                reached_eof = false;
                let target_frame =
                    ((req_seek as f64 / 1000.0) * target_rate as f64) as u64;
                if let Ok(mut buf) = pcm.lock() {
                    buf.ring.clear();
                    buf.played_frames = target_frame;
                    buf.decode_finished = false;
                }
            }
        }

        // 2. Backpressure: never decode ahead more than ~2 seconds into RAM (~768 KB!)
        let ring_len = pcm.lock().map(|b| b.ring.len()).unwrap_or(0);
        if reached_eof || ring_len >= ring_high_water_samples {
            let wait_dur = if reached_eof || !is_playing.load(Ordering::Relaxed) {
                Duration::from_millis(120)
            } else {
                Duration::from_millis(35)
            };
            let (lock, cvar) = &*wake_signal;
            if let Ok(g) = lock.lock() {
                let _ = cvar.wait_timeout(g, wait_dur);
            }
            continue;
        }

        let packet = match format.next_packet() {
            Ok(p) => p,
            Err(SymphoniaError::IoError(ref e))
                if e.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                if let Ok(mut buf) = pcm.lock() {
                    if !pending_batch.is_empty() {
                        buf.ring.extend(pending_batch.drain(..));
                        buf.had_audio = true;
                    }
                    buf.decode_finished = true;
                }
                if !started_playback {
                    let has_audio = pcm.lock().map(|b| b.had_audio).unwrap_or(false);
                    if has_audio {
                        started_playback = true;
                        is_playing.store(true, Ordering::SeqCst);
                        AudioEngine::start_stream_static(
                            &stream_slot,
                            &output_sample_rate,
                            &pcm,
                            &is_playing,
                            &track_ended,
                            &volume_bits,
                        );
                        if let Ok(mut m) = meta.lock() {
                            m.status = "playing".into();
                        }
                    } else {
                        return Err("Audio stream contained no decodable frames".into());
                    }
                }
                reached_eof = true;
                continue;
            }
            Err(_) => {
                if let Ok(mut buf) = pcm.lock() {
                    if !pending_batch.is_empty() {
                        buf.ring.extend(pending_batch.drain(..));
                        buf.had_audio = true;
                    }
                    buf.decode_finished = true;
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
            Err(_) => {
                if let Ok(mut buf) = pcm.lock() {
                    buf.decode_finished = true;
                }
                reached_eof = true;
                continue;
            }
        };

        let spec = *decoded.spec();
        let src_rate = spec.rate;
        let channels = spec.channels.count().max(1);

        let sb = sample_buf
            .get_or_insert_with(|| SampleBuffer::<f32>::new(decoded.capacity() as u64, spec));
        sb.copy_interleaved_ref(decoded);
        let raw = sb.samples();
        if channels == 2 && (src_rate == target_rate || src_rate == 0 || target_rate == 0) {
            pending_batch.extend_from_slice(raw);
        } else {
            let stereo = to_stereo(raw, channels);
            if src_rate == target_rate || src_rate == 0 || target_rate == 0 {
                pending_batch.extend_from_slice(&stereo);
            } else {
                let resampled = resample_stereo(&stereo, src_rate, target_rate);
                pending_batch.extend_from_slice(&resampled);
            }
        }

        // Flush quickly for low latency on start, then in ~0.2s chunks to minimize lock contention
        let flush_size = if started_playback {
            (target_rate as usize / 5) * 2
        } else {
            start_threshold_samples
        };

        if pending_batch.len() >= flush_size {
            if generation.load(Ordering::SeqCst) != gen {
                return Ok(());
            }
            if let Ok(mut buf) = pcm.lock() {
                buf.ring.extend(pending_batch.drain(..));
                buf.had_audio = true;
            }

            if !started_playback {
                started_playback = true;
                is_playing.store(true, Ordering::SeqCst);
                AudioEngine::start_stream_static(
                    &stream_slot,
                    &output_sample_rate,
                    &pcm,
                    &is_playing,
                    &track_ended,
                    &volume_bits,
                );
                if let Ok(mut m) = meta.lock() {
                    m.status = "playing".into();
                }
            }
        }
    }
}

fn to_stereo(raw: &[f32], channels: usize) -> Vec<f32> {
    if channels == 2 {
        return raw.to_vec();
    }
    let frames = raw.len() / channels;
    let mut out = Vec::with_capacity(frames * 2);
    for f in 0..frames {
        let base = f * channels;
        let l = raw[base];
        let r = if channels >= 2 { raw[base + 1] } else { l };
        out.push(l);
        out.push(r);
    }
    out
}

fn resample_stereo(input: &[f32], src_rate: u32, dst_rate: u32) -> Vec<f32> {
    if src_rate == 0 || dst_rate == 0 || src_rate == dst_rate || input.len() < 4 {
        return input.to_vec();
    }
    let src_frames = input.len() / 2;
    let ratio = src_rate as f64 / dst_rate as f64;
    let dst_frames = ((src_frames as f64) / ratio).round() as usize;
    let mut out = Vec::with_capacity(dst_frames * 2);

    for i in 0..dst_frames {
        let pos = i as f64 * ratio;
        let idx = (pos as usize).min(src_frames.saturating_sub(1));
        let next = (idx + 1).min(src_frames.saturating_sub(1));
        let frac = (pos - idx as f64) as f32;

        let l0 = input[idx * 2];
        let r0 = input[idx * 2 + 1];
        let l1 = input[next * 2];
        let r1 = input[next * 2 + 1];

        out.push(l0 + (l1 - l0) * frac);
        out.push(r0 + (r1 - r0) * frac);
    }
    out
}

fn init_cpal_stream(
    pcm: Arc<Mutex<PcmBuffer>>,
    is_playing: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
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

    let err_fn = |err| {
        eprintln!("WASAPI error: {err}");
    };

    let stream = match sample_format {
        SampleFormat::F32 => device
            .build_output_stream(
                &config,
                move |data: &mut [f32], _| {
                    fill_output_f32(
                        data,
                        out_channels,
                        &pcm,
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
            let mut scratch = Vec::<f32>::new();
            device
                .build_output_stream(
                    &config,
                    move |data: &mut [i16], _| {
                        scratch.resize(data.len(), 0.0);
                        fill_output_f32(
                            &mut scratch,
                            out_channels,
                            &pcm,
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
        SampleFormat::U16 => {
            let mut scratch = Vec::<f32>::new();
            device
                .build_output_stream(
                    &config,
                    move |data: &mut [u16], _| {
                        scratch.resize(data.len(), 0.0);
                        fill_output_f32(
                            &mut scratch,
                            out_channels,
                            &pcm,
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
        other => return Err(format!("Formato de audio no soportado: {other:?}")),
    };

    // Start paused so WASAPI stays 100% dormant (0.0% CPU) until playback actually starts!
    let _ = stream.pause();

    Ok((stream, sample_rate))
}

fn fill_output_f32(
    data: &mut [f32],
    out_channels: usize,
    pcm: &Arc<Mutex<PcmBuffer>>,
    is_playing: &Arc<AtomicBool>,
    track_ended: &Arc<AtomicBool>,
    volume_bits: &Arc<AtomicU32>,
) {
    if !is_playing.load(Ordering::Relaxed) {
        data.fill(0.0);
        return;
    }

    let raw_vol = f32::from_bits(volume_bits.load(Ordering::Relaxed));
    let gain = raw_vol * raw_vol;

    let Ok(mut buf) = pcm.try_lock() else {
        data.fill(0.0);
        return;
    };

    let out_frames = data.len() / out_channels.max(1);
    for frame in 0..out_frames {
        let base = frame * out_channels;
        if buf.ring.len() >= 2 {
            let l = buf.ring.pop_front().unwrap_or(0.0) * gain;
            let r = buf.ring.pop_front().unwrap_or(0.0) * gain;
            buf.played_frames = buf.played_frames.saturating_add(1);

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
            for ch in 0..out_channels {
                data[base + ch] = 0.0;
            }
            if buf.decode_finished && buf.had_audio {
                is_playing.store(false, Ordering::SeqCst);
                track_ended.store(true, Ordering::SeqCst);
            }
        }
    }
}
