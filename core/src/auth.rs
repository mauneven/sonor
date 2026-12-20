use crate::models::AccountSession;
use crate::win11::{dpapi_decrypt, dpapi_encrypt};
use directories::ProjectDirs;
use sha1::{Digest, Sha1};
use std::fmt::Write as _;
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

const ORIGIN: &str = "https://music.youtube.com";
static TEMP_WRITE_SEQ: AtomicU64 = AtomicU64::new(1);

fn session_file_path() -> Option<PathBuf> {
    ProjectDirs::from("com", "sonor", "Sonor").map(|dirs| dirs.data_local_dir().join("session.dpapi"))
}

pub fn load_saved_session() -> Option<AccountSession> {
    let path = session_file_path()?;
    let encrypted = fs::read(path).ok()?;
    let decrypted = dpapi_decrypt(&encrypted).ok()?;
    serde_json::from_slice::<AccountSession>(&decrypted).ok()
}

pub fn save_session(session: &AccountSession) -> Result<(), String> {
    let path = session_file_path().ok_or("Could not resolve local data directory")?;
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("Failed to create directory: {e}"))?;
    }
    let json =
        serde_json::to_vec(session).map_err(|e| format!("Failed to serialize session: {e}"))?;
    let encrypted = dpapi_encrypt(&json)?;
    let seq = TEMP_WRITE_SEQ.fetch_add(1, Ordering::Relaxed);
    let tmp = path.with_extension(format!("dpapi.{}.{seq}.tmp", std::process::id()));
    fs::write(&tmp, encrypted).map_err(|e| format!("Failed to write temp session: {e}"))?;
    if let Err(e) = fs::rename(&tmp, &path) {
        let _ = fs::remove_file(&tmp);
        return Err(format!("Failed to save session: {e}"));
    }
    Ok(())
}

pub fn clear_saved_session() {
    if let Some(path) = session_file_path() {
        let _ = fs::remove_file(path);
    }
}

fn hash_sapisid_token(now: u64, value: &str, origin: &str) -> String {
    let payload = format!("{now} {value} {origin}");
    let mut hasher = Sha1::new();
    hasher.update(payload.as_bytes());
    let digest = hasher.finalize();
    let mut hex = String::with_capacity(40);
    for b in digest {
        let _ = write!(&mut hex, "{b:02x}");
    }
    format!("{now}_{hex}")
}

pub fn compute_sapisidhash(sapisid: &str) -> String {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    format!("SAPISIDHASH {}", hash_sapisid_token(now, sapisid, ORIGIN))
}

/// Builds the full YouTube `Authorization` header (`SAPISIDHASH`, `SAPISID1PHASH`, `SAPISID3PHASH`)
/// hashed against the EXACT target `origin` (e.g. `https://music.youtube.com` or `https://www.youtube.com`)
/// so Google's InnerTube endpoints NEVER reject the signature due to origin mismatch.
pub fn compute_authorization_header_for_origin(
    cookie_header: &str,
    fallback_sapisid: &str,
    origin: &str,
) -> String {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();

    let sapisid = extract_cookie_value(cookie_header, "SAPISID")
        .or_else(|| extract_cookie_value(cookie_header, "__Secure-3PAPISID"))
        .unwrap_or_else(|| fallback_sapisid.to_string());

    let mut parts = vec![format!(
        "SAPISIDHASH {}",
        hash_sapisid_token(now, &sapisid, origin)
    )];

    if let Some(p1) = extract_cookie_value(cookie_header, "__Secure-1PAPISID") {
        parts.push(format!(
            "SAPISID1PHASH {}",
            hash_sapisid_token(now, &p1, origin)
        ));
    }
    if let Some(p3) = extract_cookie_value(cookie_header, "__Secure-3PAPISID") {
        parts.push(format!(
            "SAPISID3PHASH {}",
            hash_sapisid_token(now, &p3, origin)
        ));
    }

    parts.join(" ")
}

/// Builds the full YouTube Music `Authorization` header (`SAPISIDHASH`, `SAPISID1PHASH`, `SAPISID3PHASH`)
/// matching the official `WEB_REMIX` web client so personalized account endpoints authenticate cleanly.
pub fn compute_authorization_header(cookie_header: &str, fallback_sapisid: &str) -> String {
    compute_authorization_header_for_origin(cookie_header, fallback_sapisid, ORIGIN)
}

pub fn parse_cookie_header(cookie_str: &str) -> Result<(String, String), String> {
    let cleaned: String = cookie_str
        .chars()
        .filter(|&c| c != '\r' && c != '\n')
        .collect();
    let mut trimmed = cleaned.trim();
    if let Some(rest) = trimmed
        .strip_prefix("Cookie:")
        .or_else(|| trimmed.strip_prefix("cookie:"))
    {
        trimmed = rest.trim();
    }
    if trimmed.is_empty() {
        return Err("Empty cookies".into());
    }
    let sapisid = extract_cookie_value(trimmed, "__Secure-3PAPISID")
        .or_else(|| extract_cookie_value(trimmed, "SAPISID"))
        .or_else(|| extract_cookie_value(trimmed, "__Secure-1PAPISID"))
        .ok_or("Google session cookie (SAPISID) was not found")?;

    Ok((trimmed.to_string(), sapisid))
}

fn extract_cookie_value(cookie_header: &str, name: &str) -> Option<String> {
    for part in cookie_header.split(';') {
        let p = part.trim();
        if let Some((k, v)) = p.split_once('=') {
            if k.trim() == name {
                let val = v.trim();
                if !val.is_empty() {
                    return Some(val.to_string());
                }
            }
        }
    }
    None
}
