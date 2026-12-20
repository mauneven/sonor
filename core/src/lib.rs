pub mod audio;
pub mod auth;
pub mod innertube;
pub mod lyrics;
pub mod models;
pub mod win11;

use crate::audio::AudioEngine;
use crate::models::{
    AccountSession, AppSettings, AudioStreamInfo, LyricsState, PublicAccountInfo, SearchFilter,
};
use directories::ProjectDirs;
use reqwest::Client;
use serde::Serialize;
use std::ffi::{CStr, CString, c_char};
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};
use std::time::Duration;
use tokio::runtime::Runtime;

static SETTINGS_TMP_SEQ: AtomicU64 = AtomicU64::new(1);

struct CoreContext {
    rt: Runtime,
    client: Client,
    audio: AudioEngine,
    session: Mutex<Option<AccountSession>>,
    settings: Mutex<AppSettings>,
}

static CORE: OnceLock<CoreContext> = OnceLock::new();

fn settings_file_path() -> Option<PathBuf> {
    ProjectDirs::from("com", "sonor", "Sonor")
        .map(|dirs| dirs.data_local_dir().join("settings.json"))
}

fn load_settings() -> AppSettings {
    let mut s = settings_file_path()
        .and_then(|p| fs::read_to_string(p).ok())
        .and_then(|s| serde_json::from_str::<AppSettings>(&s).ok())
        .unwrap_or_default();
    s.normalize();
    s
}

fn save_settings(settings: &AppSettings) {
    if let Some(path) = settings_file_path() {
        if let Some(parent) = path.parent() {
            let _ = fs::create_dir_all(parent);
        }
        if let Ok(json) = serde_json::to_string_pretty(settings) {
            let seq = SETTINGS_TMP_SEQ.fetch_add(1, Ordering::Relaxed);
            let tmp = path.with_extension(format!("json.{}.{seq}.tmp", std::process::id()));
            if fs::write(&tmp, json).is_ok() {
                if fs::rename(&tmp, &path).is_err() {
                    let _ = fs::remove_file(&tmp);
                }
            } else {
                let _ = fs::remove_file(&tmp);
            }
        }
    }
}

fn ctx() -> &'static CoreContext {
    CORE.get_or_init(|| {
        let rt = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .max_blocking_threads(6)
            .thread_name("sonor-rt")
            .enable_all()
            .build()
            .expect("Failed to create Tokio runtime");
        let client = Client::builder()
            .timeout(Duration::from_secs(25))
            .tcp_nodelay(true)
            .pool_max_idle_per_host(4)
            .pool_idle_timeout(Duration::from_secs(30))
            .build()
            .unwrap_or_else(|_| Client::new());
        let audio = AudioEngine::new();
        let saved = auth::load_saved_session();
        let settings = load_settings();
        // Pre-warm clean anonymous visitorData in background so first play has zero extra round-trip
        // and never uses a signed-in WEB_REMIX cookie-bound visitorData!
        let warm_client = client.clone();
        rt.spawn(async move {
            innertube::warm_visitor_data(&warm_client).await;
        });
        CoreContext {
            rt,
            client,
            audio,
            session: Mutex::new(saved),
            settings: Mutex::new(settings),
        }
    })
}

fn current_session() -> Option<AccountSession> {
    ctx().session.lock().ok().and_then(|g| g.clone())
}

fn current_settings() -> AppSettings {
    ctx()
        .settings
        .lock()
        .map(|g| g.clone())
        .unwrap_or_default()
}

#[derive(Serialize)]
struct FfiEnvelope<T: Serialize> {
    ok: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    data: Option<T>,
    #[serde(skip_serializing_if = "Option::is_none")]
    error: Option<String>,
}

fn to_c_json<T: Serialize>(res: Result<T, String>) -> *mut c_char {
    let env = match res {
        Ok(d) => FfiEnvelope {
            ok: true,
            data: Some(d),
            error: None,
        },
        Err(e) => FfiEnvelope {
            ok: false,
            data: None,
            error: Some(e),
        },
    };
    let s = serde_json::to_string(&env)
        .unwrap_or_else(|_| r#"{"ok":false,"error":"serialize"}"#.into());
    CString::new(s)
        .unwrap_or_else(|_| CString::new(r#"{"ok":false,"error":"nul"}"#).unwrap())
        .into_raw()
}

/// Guards all FFI entry points so a Rust panic can NEVER unwind across `extern "C"` (UB).
fn ffi_guard<T: Serialize, F: FnOnce() -> Result<T, String> + std::panic::UnwindSafe>(
    f: F,
) -> *mut c_char {
    match std::panic::catch_unwind(f) {
        Ok(res) => to_c_json(res),
        Err(_) => to_c_json::<T>(Err("Unexpected internal error in audio engine".into())),
    }
}

fn ffi_guard_void<F: FnOnce() + std::panic::UnwindSafe>(f: F) {
    let _ = std::panic::catch_unwind(f);
}

unsafe fn from_c_str(ptr: *const c_char) -> String {
    if ptr.is_null() {
        return String::new();
    }
    CStr::from_ptr(ptr).to_string_lossy().into_owned()
}

#[no_mangle]
pub extern "C" fn sonor_init() {
    ffi_guard_void(|| {
        let _ = ctx();
    });
}

#[no_mangle]
pub unsafe extern "C" fn sonor_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        let _ = CString::from_raw(ptr);
    }
}

#[no_mangle]
pub extern "C" fn sonor_get_settings() -> *mut c_char {
    ffi_guard(|| Ok(current_settings()))
}

#[no_mangle]
pub unsafe extern "C" fn sonor_set_settings(json_ptr: *const c_char) -> *mut c_char {
    let raw = from_c_str(json_ptr);
    ffi_guard(move || match serde_json::from_str::<AppSettings>(&raw) {
        Ok(mut s) => {
            s.normalize();
            let c = ctx();
            let quality_changed = if let Ok(mut guard) = c.settings.lock() {
                let changed = guard.audio_quality != s.audio_quality;
                *guard = s.clone();
                save_settings(&s);
                changed
            } else {
                save_settings(&s);
                false
            };
            if quality_changed {
                c.audio.clear_preload();
            }
            Ok(s)
        }
        Err(e) => Err(format!("Invalid settings: {e}")),
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_search(
    query: *const c_char,
    filter: *const c_char,
) -> *mut c_char {
    let q = from_c_str(query);
    let f = SearchFilter::parse(&from_c_str(filter));
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::search(
            &c.client,
            &q,
            f,
            &settings.language,
            sess.as_ref(),
        ))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_search_suggestions(query: *const c_char) -> *mut c_char {
    let q = from_c_str(query);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::search_suggestions(
            &c.client,
            &q,
            &settings.language,
            sess.as_ref(),
        ))
    })
}

#[no_mangle]
pub extern "C" fn sonor_get_home() -> *mut c_char {
    ffi_guard(|| {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::get_home(&c.client, &settings.language, sess.as_ref()))
    })
}

#[no_mangle]
pub extern "C" fn sonor_get_explore() -> *mut c_char {
    ffi_guard(|| {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::get_explore(&c.client, &settings.language, sess.as_ref()))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_browse(
    browse_id: *const c_char,
    params: *const c_char,
) -> *mut c_char {
    let bid = from_c_str(browse_id);
    let p = from_c_str(params);
    ffi_guard(move || {
        let p_opt = if p.is_empty() { None } else { Some(p.as_str()) };
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::browse_shelves(
            &c.client,
            &bid,
            p_opt,
            &settings.language,
            sess.as_ref(),
        ))
    })
}

#[no_mangle]
pub extern "C" fn sonor_get_library() -> *mut c_char {
    ffi_guard(|| {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::get_library(&c.client, &settings.language, sess.as_ref()))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_get_collection(browse_id: *const c_char) -> *mut c_char {
    let bid = from_c_str(browse_id);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::get_collection(
            &c.client,
            &bid,
            &settings.language,
            sess.as_ref(),
        ))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_get_artist(
    browse_id: *const c_char,
    fallback_name: *const c_char,
) -> *mut c_char {
    let bid = from_c_str(browse_id);
    let name = from_c_str(fallback_name);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::get_artist(
            &c.client,
            &bid,
            &name,
            &settings.language,
            sess.as_ref(),
        ))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_resolve_album(
    video_id: *const c_char,
    title: *const c_char,
    artist: *const c_char,
    album_hint: *const c_char,
) -> *mut c_char {
    let vid = from_c_str(video_id);
    let t = from_c_str(title);
    let a = from_c_str(artist);
    let alb = from_c_str(album_hint);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        let alb_opt = if alb.is_empty() { None } else { Some(alb.as_str()) };
        c.rt.block_on(innertube::resolve_album_browse_id(
            &c.client,
            &vid,
            &t,
            &a,
            alb_opt,
            &settings.language,
            sess.as_ref(),
        ))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_create_playlist(
    title: *const c_char,
    description: *const c_char,
    privacy: *const c_char,
) -> *mut c_char {
    let t = from_c_str(title);
    let d = from_c_str(description);
    let p = from_c_str(privacy);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::create_playlist(
            &c.client,
            &t,
            &d,
            &p,
            &settings.language,
            sess.as_ref(),
        ))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_add_to_playlist(
    playlist_id: *const c_char,
    video_id: *const c_char,
) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    let vid = from_c_str(video_id);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::add_to_playlist(
            &c.client,
            &pid,
            &vid,
            &settings.language,
            sess.as_ref(),
        ))
        .map(|_| true)
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_remove_from_playlist(
    playlist_id: *const c_char,
    video_id: *const c_char,
    set_video_id: *const c_char,
) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    let vid = from_c_str(video_id);
    let svid = from_c_str(set_video_id);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::remove_from_playlist(
            &c.client,
            &pid,
            &vid,
            &svid,
            &settings.language,
            sess.as_ref(),
        ))
        .map(|_| true)
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_edit_playlist(
    playlist_id: *const c_char,
    title: *const c_char,
    description: *const c_char,
) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    let t = from_c_str(title);
    let d = from_c_str(description);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::edit_playlist_metadata(
            &c.client,
            &pid,
            &t,
            &d,
            &settings.language,
            sess.as_ref(),
        ))
        .map(|_| true)
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_delete_playlist(playlist_id: *const c_char) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::delete_playlist(
            &c.client,
            &pid,
            &settings.language,
            sess.as_ref(),
        ))
        .map(|_| true)
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_rate_song(video_id: *const c_char, like: bool) -> *mut c_char {
    let vid = from_c_str(video_id);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::rate_song(
            &c.client,
            &vid,
            like,
            &settings.language,
            sess.as_ref(),
        ))
        .map(|_| true)
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_rate_playlist(playlist_id: *const c_char, like: bool) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::rate_playlist(
            &c.client,
            &pid,
            like,
            &settings.language,
            sess.as_ref(),
        ))
        .map(|_| true)
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_set_playlist_thumbnail(
    playlist_id: *const c_char,
    image_path: *const c_char,
) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    let path = from_c_str(image_path);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::set_playlist_thumbnail(
            &c.client,
            &pid,
            &path,
            &settings.language,
            sess.as_ref(),
        ))
        .map(|_| true)
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_upload_song(file_path: *const c_char) -> *mut c_char {
    let path = from_c_str(file_path);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        c.rt.block_on(innertube::upload_song(&c.client, &path, sess.as_ref()))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_play(video_id: *const c_char, duration_hint: f64) -> *mut c_char {
    let vid = from_c_str(video_id);
    ffi_guard(move || {
        let c = ctx();
        let track_gen = c.audio.begin_loading(duration_hint);
        let sess = current_session();
        let settings = current_settings();

        // Instant volatile RAM preload hit -> zero network round-trip!
        if c.audio.current_generation() == track_gen {
            if let Some(preloaded) = c.audio.take_preloaded(&vid, &settings.audio_quality) {
                let info = AudioStreamInfo {
                    bitrate_kbps: preloaded.bitrate_kbps,
                    itag: preloaded.itag,
                    duration_secs: if preloaded.duration_secs > 0.0 {
                        preloaded.duration_secs
                    } else {
                        duration_hint
                    },
                };
                c.audio.load_preloaded_async(&c.rt, preloaded, track_gen);
                return Ok(info);
            }
        }

        let cands_res = c.rt.block_on(innertube::get_audio_candidates(
            &c.client,
            &vid,
            &settings.audio_quality,
            sess.as_ref(),
        ));

        match cands_res {
            Ok(cands) => {
                let first = &cands[0];
                let info = AudioStreamInfo {
                    bitrate_kbps: first.bitrate_kbps,
                    itag: first.itag,
                    duration_secs: if first.duration_secs > 0.0 {
                        first.duration_secs
                    } else {
                        duration_hint
                    },
                };
                c.audio.load_candidates_async(
                    &c.rt,
                    c.client.clone(),
                    vid,
                    settings.audio_quality,
                    sess,
                    cands,
                    track_gen,
                );
                Ok(info)
            }
            Err(e) => {
                c.audio.set_error(track_gen, e.clone());
                Err(e)
            }
        }
    })
}

/// Non-blocking single-track volatile RAM preload for the next queued song (0 disk writes).
#[no_mangle]
pub unsafe extern "C" fn sonor_preload(video_id: *const c_char) {
    let vid = from_c_str(video_id);
    ffi_guard_void(move || {
        if vid.trim().is_empty() {
            return;
        }
        let c = ctx();
        let settings = current_settings();
        if c.audio.has_preloaded(&vid, &settings.audio_quality) {
            return;
        }
        let pgen = c.audio.begin_preload_generation();
        let sess = current_session();
        let client = c.client.clone();
        let quality = settings.audio_quality;

        c.rt.spawn(async move {
            if let Ok(cands) =
                innertube::get_audio_candidates(&client, &vid, &quality, sess.as_ref()).await
            {
                let c2 = ctx();
                c2.audio
                    .preload_candidates_async(&c2.rt, client, vid, quality, cands, pgen);
            }
        });
    });
}

#[no_mangle]
pub unsafe extern "C" fn sonor_get_up_next(video_id: *const c_char) -> *mut c_char {
    let vid = from_c_str(video_id);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();
        c.rt.block_on(innertube::get_up_next(
            &c.client,
            &vid,
            &settings.language,
            sess.as_ref(),
        ))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_get_lyrics(
    video_id: *const c_char,
    title: *const c_char,
    artist: *const c_char,
    duration_secs: f64,
) -> *mut c_char {
    let vid = from_c_str(video_id);
    let t = from_c_str(title);
    let a = from_c_str(artist);
    ffi_guard(move || {
        let c = ctx();
        let sess = current_session();
        let settings = current_settings();

        let lrc = c.rt.block_on(async {
            let res = lyrics::fetch_synced_lyrics(&c.client, &t, &a, duration_secs).await;
            if matches!(res, LyricsState::NotFound) {
                innertube::get_ytm_lyrics_fallback(&c.client, &vid, &settings.language, sess.as_ref())
                    .await
            } else {
                res
            }
        });
        Ok(lrc)
    })
}

#[no_mangle]
pub extern "C" fn sonor_playback_state() -> *mut c_char {
    ffi_guard(|| Ok(ctx().audio.snapshot()))
}

#[no_mangle]
pub extern "C" fn sonor_pause() {
    ffi_guard_void(|| ctx().audio.pause());
}

#[no_mangle]
pub extern "C" fn sonor_resume() {
    ffi_guard_void(|| ctx().audio.play());
}

#[no_mangle]
pub extern "C" fn sonor_stop() {
    ffi_guard_void(|| ctx().audio.stop());
}

#[no_mangle]
pub extern "C" fn sonor_seek(seconds: f64) {
    ffi_guard_void(|| ctx().audio.seek(seconds));
}

#[no_mangle]
pub extern "C" fn sonor_set_volume(volume: f32) {
    ffi_guard_void(|| ctx().audio.set_volume(volume));
}

#[no_mangle]
pub extern "C" fn sonor_get_account() -> *mut c_char {
    ffi_guard(|| {
        let sess = current_session();
        Ok(PublicAccountInfo::from(sess.as_ref()))
    })
}

#[no_mangle]
pub unsafe extern "C" fn sonor_sign_in_cookies(cookie_header: *const c_char) -> *mut c_char {
    let raw = from_c_str(cookie_header);
    ffi_guard(move || {
        let (cookie, sapisid) = auth::parse_cookie_header(&raw)?;
        let c = ctx();
        let session = c
            .rt
            .block_on(innertube::verify_account(&c.client, cookie, sapisid))?;
        auth::save_session(&session)?;
        let info = PublicAccountInfo::from(Some(&session));
        if let Ok(mut guard) = c.session.lock() {
            *guard = Some(session);
        }
        c.audio.clear_preload();
        Ok(info)
    })
}

#[no_mangle]
pub extern "C" fn sonor_sign_out() {
    ffi_guard_void(|| {
        ctx().audio.clear_preload();
        auth::clear_saved_session();
        if let Ok(mut guard) = ctx().session.lock() {
            *guard = None;
        }
    });
}

#[no_mangle]
pub extern "C" fn sonor_get_session_cookies() -> *mut c_char {
    ffi_guard(|| Ok(current_session().map(|s| s.cookie).unwrap_or_default()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{AppSettings, LyricsState, SearchFilter, parse_duration_text};

    #[test]
    fn unit_duration_and_settings_defaults() {
        assert_eq!(parse_duration_text("3:45"), 225.0);
        assert_eq!(parse_duration_text("1:02:03"), 3723.0);
        assert_eq!(parse_duration_text("invalid"), 0.0);

        let def = AppSettings::default();
        assert_eq!(def.language, "en");
        assert_eq!(def.audio_quality, "max");
        assert_eq!(def.sidebar_width, 392.0);

        // Old settings.json without sidebar_width deserializes cleanly with default 392.0
        let legacy: AppSettings =
            serde_json::from_str(r#"{"language":"en","audio_quality":"high"}"#).unwrap();
        assert_eq!(legacy.language, "en");
        assert_eq!(legacy.audio_quality, "high");
        assert_eq!(legacy.sidebar_width, 392.0);
    }

    #[test]
    fn unit_auth_cookie_and_sapisidhash() {
        let (cookie, sapisid) = auth::parse_cookie_header(
            "SID=abc; __Secure-3PAPISID=tok123/xyz; PREF=f6=40000000",
        )
        .unwrap();
        assert!(cookie.contains("SID=abc"));
        assert_eq!(sapisid, "tok123/xyz");

        let hash = auth::compute_sapisidhash(&sapisid);
        assert!(hash.starts_with("SAPISIDHASH "));
        assert_eq!(hash.split('_').count(), 2);

        assert!(auth::parse_cookie_header("SID=only_no_sapisid").is_err());
    }

    #[test]
    fn unit_lrc_synced_lyrics_parsing() {
        let raw = "[00:10.50] First line\n[00:25.00][01:02.25] Chorus\n[00:40.00] Second verse";
        let lines = lyrics::parse_lrc(raw);
        assert_eq!(lines.len(), 4);
        assert_eq!(lines[0].text, "First line");
        assert_eq!(lines[1].text, "Chorus");
        assert_eq!(lines[2].text, "Second verse");
        assert_eq!(lines[3].text, "Chorus");
        assert!((lines[3].time_secs - 62.25).abs() < 0.01);

        // Unicode safety: Turkish İ expands byte length in to_lowercase() — must NEVER panic!
        assert_eq!(lyrics::clean_track_title("İstanbul (Official Video)"), "İstanbul");
        assert_eq!(lyrics::clean_track_title("Canción (feat. Invitado)"), "Canción");
    }

    #[test]
    fn unit_playlist_ownership_strict() {
        // Owned playlist with editor/delete endpoints -> editable ONLY when signed in
        assert!(innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "PL123", true));
        assert!(innertube::is_collection_editable(r#"{"deletePlaylistEndpoint":{}}"#, "PL123", true));
        assert!(!innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "PL123", false));

        // Other users' public playlists (even with playlistSetVideoId) -> NOT editable!
        assert!(!innertube::is_collection_editable(r#"{"playlistSetVideoId":"abc"}"#, "PLother", true));

        // System playlists, mixes, and albums -> NEVER editable!
        assert!(!innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "LM", true));
        assert!(!innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "RDCLAK5uy_abc", true));
        assert!(!innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "MPREb_album", true));
    }

    #[test]
    fn unit_ffi_guard_catches_panic_safely() {
        let ptr = ffi_guard::<String, _>(|| -> Result<String, String> {
            panic!("simulated internal panic");
        });
        assert!(!ptr.is_null());
        let json = unsafe {
            let s = CStr::from_ptr(ptr).to_string_lossy().into_owned();
            sonor_free_string(ptr);
            s
        };
        assert!(json.contains(r#""ok":false"#), "Expected ok:false JSON, got {json}");
    }

    #[test]
    fn unit_audio_preload_single_slot_hit_miss_and_clear() {
        let engine = audio::AudioEngine::new();
        assert!(!engine.has_preloaded("vid_a", "high"));

        engine.store_preloaded(audio::PreloadedAudio {
            video_id: "vid_a".into(),
            quality: "high".into(),
            bytes: vec![1, 2, 3, 4],
            bitrate_kbps: 128,
            itag: 140,
            duration_secs: 200.0,
        });
        assert!(engine.has_preloaded("vid_a", "high"));
        // Different quality is a miss
        assert!(!engine.has_preloaded("vid_a", "low"));
        assert!(engine.take_preloaded("vid_a", "low").is_none());

        // Matching quality consumes once and frees RAM slot
        let taken = engine.take_preloaded("vid_a", "high");
        assert!(taken.is_some());
        assert_eq!(taken.unwrap().bytes.len(), 4);
        assert!(!engine.has_preloaded("vid_a", "high"));

        // Storing a second track replaces previous single slot; clear_preload frees it
        engine.store_preloaded(audio::PreloadedAudio {
            video_id: "vid_b".into(),
            quality: "high".into(),
            bytes: vec![9, 9],
            bitrate_kbps: 128,
            itag: 140,
            duration_secs: 180.0,
        });
        engine.clear_preload();
        assert!(!engine.has_preloaded("vid_b", "high"));
    }

    #[test]
    fn unit_youtube_hl_resolves_all_20_store_languages() {
        let expected = [
            ("en", "en"), ("es", "es"), ("pt", "pt"), ("zh-CN", "zh-CN"), ("zh-TW", "zh-TW"),
            ("zh-Hans-CN", "zh-CN"), ("zh-HK", "zh-TW"), ("fr-FR", "fr"), ("de", "de"),
            ("it", "it"), ("ja-JP", "ja"), ("ko-KR", "ko"), ("ru", "ru"), ("ar-SA", "ar"),
            ("hi-IN", "hi"), ("tr", "tr"), ("pl", "pl"), ("nl", "nl"), ("id", "id"),
            ("vi", "vi"), ("th", "th"), ("uk", "uk"), ("unknown-xx", "en"),
        ];
        for (input, want) in expected {
            assert_eq!(innertube::resolve_youtube_hl(input), want, "input={input}");
        }
    }

    #[test]
    fn live_search_home_explore_lyrics_and_audio_decode() {
        let rt = Runtime::new().unwrap();
        let client = Client::builder()
            .timeout(Duration::from_secs(20))
            .build()
            .unwrap();
        rt.block_on(async {
            // 1. Live Search (Songs + Albums + Playlists!)
            let results = innertube::search(&client, "Daft Punk Instant Crush", SearchFilter::Songs, "es", None)
                .await
                .expect("search failed");
            assert!(!results.is_empty(), "Search returned 0 tracks");

            let albums = innertube::search(&client, "Daft Punk Random Access Memories", SearchFilter::Albums, "es", None)
                .await
                .expect("album search failed");
            assert!(
                albums.iter().any(|a| a.browse_id.is_some()),
                "Album search returned 0 browsable albums"
            );

            let playlists = innertube::search(&client, "chill lofi", SearchFilter::Playlists, "es", None)
                .await
                .expect("playlist search failed");
            assert!(
                playlists.iter().any(|p| p.browse_id.is_some()),
                "Playlist search returned 0 browsable playlists"
            );

            // 2. Live multi-page Home (>= 4 shelves)
            let home = innertube::get_home(&client, "es", None)
                .await
                .expect("home failed");
            assert!(
                home.len() >= 4,
                "Expected rich multi-page Home (>=4 shelves), got {}",
                home.len()
            );

            // 3. Live Explore (moods + shelves)
            let explore = innertube::get_explore(&client, "es", None)
                .await
                .expect("explore failed");
            assert!(!explore.moods.is_empty(), "Explore moods empty");
            assert!(!explore.shelves.is_empty(), "Explore shelves empty");

            // 4. Live Synced Lyrics (LRCLIB)
            let lrc = lyrics::fetch_synced_lyrics(&client, "Instant Crush", "Daft Punk", 337.0).await;
            match lrc {
                LyricsState::Synced(lines) => assert!(lines.len() > 20, "Too few synced lines"),
                other => panic!("Expected synced lyrics for Instant Crush, got {other:?}"),
            }

            // 5. Live Audio stream resolution & full Symphonia AAC decode (with 403 recovery matching sonor_play!)
            let mut cands = innertube::get_audio_candidates(&client, "khnokW3Mw24", "max", None)
                .await
                .expect("candidates failed");
            assert!(!cands.is_empty());
            let gen_guard = std::sync::Arc::new(std::sync::atomic::AtomicU64::new(1));
            let mut downloaded: Option<Vec<u8>> = None;
            let mut last_err = String::new();
            for cand in &cands {
                match audio::download_candidate(&client, cand, 1, &gen_guard, 80 * 1024 * 1024).await {
                    Ok(b) if b.len() > 1_000_000 => {
                        downloaded = Some(b);
                        break;
                    }
                    Ok(b) => last_err = format!("short download ({} bytes)", b.len()),
                    Err(e) => last_err = e,
                }
            }
            if downloaded.is_none() {
                if let Ok(fresh) = innertube::get_audio_candidates_fresh(&client, "khnokW3Mw24", "max", None).await {
                    cands = fresh;
                    for cand in &cands {
                        match audio::download_candidate(&client, cand, 1, &gen_guard, 80 * 1024 * 1024).await {
                            Ok(b) if b.len() > 1_000_000 => {
                                downloaded = Some(b);
                                break;
                            }
                            Ok(b) => last_err = format!("short download ({} bytes)", b.len()),
                            Err(e) => last_err = e,
                        }
                    }
                }
            }
            let bytes = downloaded.unwrap_or_else(|| panic!("All audio candidates failed: {last_err}"));
            assert!(bytes.len() > 1_500_000, "Expected full track > 1.5 MB, got {} bytes", bytes.len());
            let pcm = audio::decode_mp4_to_pcm_test(bytes).unwrap();
            assert!(pcm > 100_000);
            println!(
                "ALL LIVE RUST CHECKS OK: search={} home_shelves={} explore_moods={} explore_shelves={} pcm={}",
                results.len(),
                home.len(),
                explore.moods.len(),
                explore.shelves.len(),
                pcm
            );
        });
    }

    #[test]
    fn settings_close_to_tray_defaults_true_and_roundtrips() {
        let def = AppSettings::default();
        assert!(def.close_to_tray);

        let legacy_json = r#"{"language":"es","audio_quality":"max","sidebar_width":400.0}"#;
        let parsed: AppSettings = serde_json::from_str(legacy_json).expect("legacy settings json");
        assert!(parsed.close_to_tray);

        let disabled_json =
            r#"{"language":"en","audio_quality":"high","sidebar_width":392.0,"close_to_tray":false}"#;
        let disabled: AppSettings = serde_json::from_str(disabled_json).expect("disabled json");
        assert!(!disabled.close_to_tray);
        assert_eq!(disabled.player_layout, "left");
        assert_eq!(disabled.account_position, "right");

        let custom_json = r#"{"language":"en","audio_quality":"max","sidebar_width":392.0,"player_layout":"BOTTOM","account_position":"LEFT"}"#;
        let mut custom: AppSettings = serde_json::from_str(custom_json).expect("custom layout json");
        custom.normalize();
        assert_eq!(custom.player_layout, "bottom");
        assert_eq!(custom.account_position, "left");

        let invalid_json = r#"{"language":"en","audio_quality":"max","player_layout":"weird","account_position":"center"}"#;
        let mut invalid: AppSettings = serde_json::from_str(invalid_json).expect("invalid layout json");
        invalid.normalize();
        assert_eq!(invalid.player_layout, "left");
        assert_eq!(invalid.account_position, "right");
    }

    #[test]
    fn unit_extract_album_library_info() {
        let sample = serde_json::json!({
            "contents": {
                "twoColumnBrowseResultsRenderer": {
                    "tabs": [{
                        "tabRenderer": {
                            "content": {
                                "sectionListRenderer": {
                                    "contents": [{
                                        "musicResponsiveHeaderRenderer": {
                                            "buttons": [{
                                                "toggleButtonRenderer": {
                                                    "isToggled": true,
                                                    "defaultIcon": { "iconType": "BOOKMARK_BORDER" },
                                                    "toggledIcon": { "iconType": "BOOKMARK" },
                                                    "defaultServiceEndpoint": {
                                                        "likeEndpoint": {
                                                            "target": { "playlistId": "OLAK5uy_abc123" }
                                                        }
                                                    }
                                                }
                                            }]
                                        }
                                    }]
                                }
                            }
                        }
                    }]
                }
            }
        });
        let (pid, saved) = innertube::extract_album_library_info(&sample);
        assert_eq!(pid.as_deref(), Some("OLAK5uy_abc123"));
        assert!(saved);
    }

    #[test]
    fn unit_compute_authorization_header_includes_all_sapisid_schemes() {
        let cookie = "SAPISID=aaa; __Secure-1PAPISID=bbb; __Secure-3PAPISID=ccc";
        let auth_hdr = auth::compute_authorization_header(cookie, "fallback");
        assert!(auth_hdr.contains("SAPISIDHASH "));
        assert!(auth_hdr.contains("SAPISID1PHASH "));
        assert!(auth_hdr.contains("SAPISID3PHASH "));

        let single = auth::compute_authorization_header("OTHER=1", "only_fallback");
        assert!(single.starts_with("SAPISIDHASH "));
        assert!(!single.contains("SAPISID1PHASH"));
        assert!(!single.contains("SAPISID3PHASH"));
    }

    #[test]
    fn unit_regression_lrc_duration_cookie_and_audio_guards() {
        // parse_lrc preserves bracketed lyric labels like [Chorus] and rejects non-finite/negative timestamps
        let raw = "[00:10.50] [Chorus]\n[00:15.00] Normal line\n[-01:00.00] Bad neg\n[NaN:00.00] Bad nan";
        let lines = lyrics::parse_lrc(raw);
        assert_eq!(lines.len(), 2);
        assert_eq!(lines[0].text, "[Chorus]");
        assert_eq!(lines[1].text, "Normal line");

        // parse_duration_text rejects NaN, inf, and negative inputs
        assert_eq!(parse_duration_text("NaN:00"), 0.0);
        assert_eq!(parse_duration_text("inf:00"), 0.0);
        assert_eq!(parse_duration_text("-3:45"), 0.0);

        // parse_cookie_header strips CR/LF and optional "Cookie:" prefix
        let (cookie, sapisid) = auth::parse_cookie_header(
            "Cookie: SID=abc;\r\n __Secure-3PAPISID=tok999/xyz\n",
        )
        .unwrap();
        assert!(!cookie.contains('\r') && !cookie.contains('\n'));
        assert!(!cookie.starts_with("Cookie:"));
        assert_eq!(sapisid, "tok999/xyz");

        // AudioEngine::set_volume(NaN) & seek(Inf/NaN) must never poison state or panic
        let engine = audio::AudioEngine::new();
        engine.set_volume(0.6);
        engine.set_volume(f32::NAN);
        engine.set_volume(f32::INFINITY);
        engine.seek(f64::NAN);
        engine.seek(f64::INFINITY);
        let snap = engine.snapshot();
        assert!(snap.position_secs.is_finite() && snap.duration_secs.is_finite());
    }

    #[test]
    fn unit_regression_innertube_album_saved_banner_metadata_and_explicit() {
        // When defaultIcon is BOOKMARK (already saved) and isToggled=false, is_saved must be TRUE
        let saved_default = serde_json::json!({
            "musicResponsiveHeaderRenderer": {
                "buttons": [{
                    "toggleButtonRenderer": {
                        "isToggled": false,
                        "defaultIcon": { "iconType": "BOOKMARK" },
                        "toggledIcon": { "iconType": "BOOKMARK_BORDER" },
                        "defaultServiceEndpoint": {
                            "likeEndpoint": { "target": { "playlistId": "OLAK5uy_saved" } }
                        }
                    }
                }]
            }
        });
        let (pid, saved) = innertube::extract_album_library_info(&saved_default);
        assert_eq!(pid.as_deref(), Some("OLAK5uy_saved"));
        assert!(saved);

        // upgrade_artist_banner_url upgrades low-res (=w226) while preserving high-res (=w1920)
        let low = "https://lh3.googleusercontent.com/abc=w226-h226-l90-rj";
        let upgraded = innertube::upgrade_artist_banner_url(low);
        assert!(upgraded.contains("=w1440-h600"), "got {upgraded}");
        let high = "https://lh3.googleusercontent.com/abc=w1920-h800-p-l90-rj";
        assert_eq!(innertube::upgrade_artist_banner_url(high), high);

        // split_metadata_parts filters non-EN/ES/PT kind tokens (Japanese/French/German) and preserves album "1989"
        let (artist_ja, album_ja, dur_ja) = innertube::split_metadata_parts(&[
            "曲".to_string(),
            "Taylor Swift".to_string(),
            "1989".to_string(),
            "3:51".to_string(),
        ]);
        assert_eq!(artist_ja, "Taylor Swift");
        assert_eq!(album_ja.as_deref(), Some("1989"));
        assert_eq!(dur_ja, "3:51");

        // has_explicit_badge AST check (no false positive on song title containing MUSIC_EXPLICIT_BADGE)
        let fake_title = serde_json::json!({ "title": "MUSIC_EXPLICIT_BADGE" });
        assert!(!innertube::has_explicit_badge(&fake_title));
        let real_badge = serde_json::json!({
            "badges": [{
                "musicInlineBadgeRenderer": {
                    "icon": { "iconType": "MUSIC_EXPLICIT_BADGE" }
                }
            }]
        });
        assert!(innertube::has_explicit_badge(&real_badge));
    }

    #[test]
    fn unit_library_uploaded_tracks_parsing_and_serde() {
        // Legacy LibraryData JSON without uploaded_tracks deserializes cleanly with empty vec
        let legacy = r#"{"playlists":[],"albums":[],"liked_tracks":[]}"#;
        let parsed: crate::models::LibraryData = serde_json::from_str(legacy).expect("legacy library json");
        assert!(parsed.uploaded_tracks.is_empty());

        // Realistic FEmusic_library_privately_owned_tracks item (t_ locker videoId in overlay play button)
        let uploaded_item = serde_json::json!({
            "overlay": {
                "musicItemThumbnailOverlayRenderer": {
                    "content": {
                        "musicPlayButtonRenderer": {
                            "playNavigationEndpoint": {
                                "watchEndpoint": {
                                    "videoId": "t_abc12345678"
                                }
                            }
                        }
                    }
                }
            },
            "thumbnail": {
                "musicThumbnailRenderer": {
                    "thumbnail": {
                        "thumbnails": [{ "url": "https://lh3.googleusercontent.com/upload=w120-h120-l90-rj", "width": 120, "height": 120 }]
                    }
                }
            },
            "flexColumns": [
                {
                    "musicResponsiveListItemFlexColumnRenderer": {
                        "text": { "runs": [{ "text": "Unreleased Demo (2024)" }] }
                    }
                },
                {
                    "musicResponsiveListItemFlexColumnRenderer": {
                        "text": { "runs": [{ "text": "My Band" }] }
                    }
                },
                {
                    "musicResponsiveListItemFlexColumnRenderer": {
                        "text": { "runs": [{ "text": "Studio Sessions" }] }
                    }
                }
            ],
            "fixedColumns": [
                {
                    "musicResponsiveListItemFixedColumnRenderer": {
                        "text": { "runs": [{ "text": "4:12" }] }
                    }
                }
            ]
        });

        let track = innertube::parse_responsive_item(&uploaded_item)
            .expect("should parse uploaded locker track");
        assert_eq!(track.video_id, "t_abc12345678");
        assert_eq!(track.title, "Unreleased Demo (2024)");
        assert_eq!(track.artist, "My Band");
        assert_eq!(track.album.as_deref(), Some("Studio Sessions"));
        assert_eq!(track.duration_secs, 252.0);
        assert!(track.high_res_thumbnail_url.contains("=w544-h544"));

        // Supported YouTube Music upload extensions check
        assert!(innertube::is_supported_upload_extension("mp3"));
        assert!(innertube::is_supported_upload_extension("FLAC"));
        assert!(innertube::is_supported_upload_extension("m4a"));
        assert!(innertube::is_supported_upload_extension("ogg"));
        assert!(innertube::is_supported_upload_extension("wma"));
        assert!(!innertube::is_supported_upload_extension("wav"));
        assert!(!innertube::is_supported_upload_extension("exe"));

        // Upload requires active Google session
        let rt = tokio::runtime::Runtime::new().unwrap();
        let client = reqwest::Client::new();
        let no_sess_err = rt
            .block_on(innertube::upload_song(&client, "nonexistent.mp3", None))
            .unwrap_err();
        assert!(no_sess_err.contains("Sign in"));

        // Origin-specific SAPISIDHASH produces distinct valid hashes for www.youtube.com vs music.youtube.com
        let h_music = auth::compute_authorization_header_for_origin(
            "SAPISID=abc123; __Secure-1PAPISID=p1; __Secure-3PAPISID=p3",
            "abc123",
            "https://music.youtube.com",
        );
        let h_www = auth::compute_authorization_header_for_origin(
            "SAPISID=abc123; __Secure-1PAPISID=p1; __Secure-3PAPISID=p3",
            "abc123",
            "https://www.youtube.com",
        );
        assert!(h_www.contains("SAPISIDHASH ") && h_www.contains("SAPISID1PHASH "));
        assert_ne!(h_music, h_www, "www.youtube.com SAPISIDHASH must differ from music.youtube.com");

        // Library artist MPLAUC normalization & parsing
        assert_eq!(
            innertube::normalize_library_artist_browse_id("MPLAUC_x5XG1OV2P6uZZ5FSM9Ttw"),
            "UC_x5XG1OV2P6uZZ5FSM9Ttw"
        );
        let lib_artist = serde_json::json!({
            "navigationEndpoint": {
                "browseEndpoint": { "browseId": "MPLAUC_testArtist123" }
            },
            "thumbnail": {
                "musicThumbnailRenderer": {
                    "thumbnail": { "thumbnails": [{ "url": "https://lh3.googleusercontent.com/a=w120-h120-l90-rj", "width": 120, "height": 120 }] }
                }
            },
            "flexColumns": [
                { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "Daft Punk" }] } } },
                { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "24 songs" }] } } }
            ]
        });
        let artist_item = innertube::parse_library_artist_responsive_item(&lib_artist)
            .expect("should parse library artist");
        assert_eq!(artist_item.browse_id, "UC_testArtist123");
        assert_eq!(artist_item.title, "Daft Punk");
        assert_eq!(artist_item.subtitle, "24 songs");
        assert_eq!(artist_item.kind, "artist");
    }
}
