use crate::models::{LyricLine, LyricsState};
use reqwest::Client;
use serde::Deserialize;

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct LrcLibResponse {
    instrumental: Option<bool>,
    synced_lyrics: Option<String>,
    plain_lyrics: Option<String>,
}

pub async fn fetch_synced_lyrics(
    client: &Client,
    title: &str,
    artist: &str,
    duration_secs: f64,
) -> LyricsState {
    let clean_title = clean_track_title(title);
    let clean_artist = clean_artist_name(artist);

    let mut url = format!(
        "https://lrclib.net/api/get?track_name={}&artist_name={}",
        urlencoding::encode(&clean_title),
        urlencoding::encode(&clean_artist)
    );
    if duration_secs > 10.0 {
        url.push_str(&format!("&duration={}", duration_secs.round() as u64));
    }

    if let Ok(resp) = client
        .get(&url)
        .header("User-Agent", "Sonor/0.2.0 (https://github.com/mauneven/sonor)")
        .send()
        .await
    {
        if resp.status().is_success() {
            if let Ok(data) = resp.json::<LrcLibResponse>().await {
                if let Some(state) = interpret_lrclib(data) {
                    return state;
                }
            }
        }
    }

    let q = format!("{clean_artist} {clean_title}");
    let search_url = format!(
        "https://lrclib.net/api/search?q={}",
        urlencoding::encode(&q)
    );
    if let Ok(resp) = client
        .get(&search_url)
        .header("User-Agent", "Sonor/0.2.0 (https://github.com/mauneven/sonor)")
        .send()
        .await
    {
        if resp.status().is_success() {
            if let Ok(list) = resp.json::<Vec<LrcLibResponse>>().await {
                for item in &list {
                    if let Some(ref synced) = item.synced_lyrics {
                        let parsed = parse_lrc(synced);
                        if !parsed.is_empty() {
                            return LyricsState::Synced(parsed);
                        }
                    }
                }
                for item in list {
                    if let Some(state) = interpret_lrclib(item) {
                        return state;
                    }
                }
            }
        }
    }

    LyricsState::NotFound
}

fn interpret_lrclib(data: LrcLibResponse) -> Option<LyricsState> {
    if data.instrumental == Some(true) {
        return Some(LyricsState::Instrumental);
    }
    if let Some(synced) = data.synced_lyrics {
        let lines = parse_lrc(&synced);
        if !lines.is_empty() {
            return Some(LyricsState::Synced(lines));
        }
    }
    if let Some(plain) = data.plain_lyrics {
        let lines: Vec<String> = plain
            .lines()
            .map(|l| l.trim().to_string())
            .filter(|l| !l.is_empty())
            .collect();
        if !lines.is_empty() {
            return Some(LyricsState::Plain(lines));
        }
    }
    None
}

pub fn parse_lrc(lrc: &str) -> Vec<LyricLine> {
    let mut lines = Vec::new();
    for raw_line in lrc.lines() {
        let mut rest = raw_line.trim();
        let mut timestamps = Vec::new();

        while rest.starts_with('[') {
            if let Some(end) = rest.find(']') {
                let tag = &rest[1..end];
                if let Some(ts) = parse_lrc_timestamp(tag) {
                    timestamps.push(ts);
                }
                rest = rest[end + 1..].trim_start();
            } else {
                break;
            }
        }

        let text = rest.trim().to_string();
        if !timestamps.is_empty() && !text.is_empty() {
            for ts in timestamps {
                lines.push(LyricLine {
                    time_secs: ts,
                    text: text.clone(),
                });
            }
        }
    }

    lines.sort_by(|a, b| {
        a.time_secs
            .partial_cmp(&b.time_secs)
            .unwrap_or(std::cmp::Ordering::Equal)
    });
    lines
}

fn parse_lrc_timestamp(tag: &str) -> Option<f64> {
    let (m_str, s_str) = tag.split_once(':')?;
    let minutes: f64 = m_str.trim().parse().ok()?;
    let seconds: f64 = s_str.trim().parse().ok()?;
    Some(minutes * 60.0 + seconds)
}

pub(crate) fn clean_track_title(title: &str) -> String {
    let mut s = title.to_string();
    for marker in [
        "(official video)",
        "(official audio)",
        "(official music video)",
        "(lyrics)",
        "(lyric video)",
        "(audio)",
        "[official video]",
        "[official audio]",
        "[lyrics]",
        "(feat.",
        "(ft.",
        "(with ",
    ] {
        if let Some(idx) = find_ascii_case_insensitive(&s, marker) {
            s.truncate(idx);
        }
    }
    s.trim().to_string()
}

/// Safe UTF-8 byte-index search for an ASCII lowercase needle inside any Unicode string (never panics).
fn find_ascii_case_insensitive(haystack: &str, ascii_lower_needle: &str) -> Option<usize> {
    let h = haystack.as_bytes();
    let n = ascii_lower_needle.as_bytes();
    if n.is_empty() || n.len() > h.len() {
        return None;
    }
    for i in 0..=(h.len() - n.len()) {
        if haystack.is_char_boundary(i)
            && h[i..i + n.len()]
                .iter()
                .zip(n.iter())
                .all(|(&a, &b)| a.to_ascii_lowercase() == b)
        {
            return Some(i);
        }
    }
    None
}

fn clean_artist_name(artist: &str) -> String {
    artist
        .split([',', '&', '•'])
        .next()
        .unwrap_or(artist)
        .replace(" - Topic", "")
        .trim()
        .to_string()
}
