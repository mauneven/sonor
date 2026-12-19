use crate::models::{LyricLine, LyricsState};
use reqwest::Client;
use serde::Deserialize;

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct LrcLibResponse {
    duration: Option<f64>,
    instrumental: Option<bool>,
    synced_lyrics: Option<String>,
    plain_lyrics: Option<String>,
}

async fn try_lrclib_get(
    client: &Client,
    track_name: &str,
    artist_name: &str,
    duration_secs: f64,
) -> Option<LyricsState> {
    let mut url = format!(
        "https://lrclib.net/api/get?track_name={}&artist_name={}",
        urlencoding::encode(track_name),
        urlencoding::encode(artist_name)
    );
    if duration_secs.is_finite() && duration_secs > 10.0 {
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
                return interpret_lrclib(data);
            }
        }
    }
    None
}

fn duration_delta(item: &LrcLibResponse, target_secs: f64) -> f64 {
    if !target_secs.is_finite() || target_secs <= 10.0 {
        return 0.0;
    }
    match item.duration {
        Some(d) if d.is_finite() && d > 0.0 => (d - target_secs).abs(),
        _ => 15.0,
    }
}

pub async fn fetch_synced_lyrics(
    client: &Client,
    title: &str,
    artist: &str,
    duration_secs: f64,
) -> LyricsState {
    let clean_title = clean_track_title(title);
    let full_artist = clean_artist_full(artist);
    let primary_artist = clean_artist_name(artist);

    if let Some(state) = try_lrclib_get(client, &clean_title, &full_artist, duration_secs).await {
        return state;
    }
    if primary_artist != full_artist {
        if let Some(state) =
            try_lrclib_get(client, &clean_title, &primary_artist, duration_secs).await
        {
            return state;
        }
    }

    let q = format!("{primary_artist} {clean_title}");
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
            if let Ok(mut list) = resp.json::<Vec<LrcLibResponse>>().await {
                let has_target_dur = duration_secs.is_finite() && duration_secs > 10.0;
                // Prefer closest duration match first (avoiding mismatched remixes/live cuts)
                if has_target_dur {
                    list.sort_by(|a, b| {
                        duration_delta(a, duration_secs)
                            .partial_cmp(&duration_delta(b, duration_secs))
                            .unwrap_or(std::cmp::Ordering::Equal)
                    });
                }

                // Pass 1: synced lyrics within ±12s of track duration (or any if duration unknown)
                for item in &list {
                    if has_target_dur && duration_delta(item, duration_secs) > 12.0 {
                        continue;
                    }
                    if let Some(ref synced) = item.synced_lyrics {
                        let parsed = parse_lrc(synced);
                        if !parsed.is_empty() {
                            return LyricsState::Synced(parsed);
                        }
                    }
                }
                // Pass 2: instrumental or plain lyrics within ±12s
                for item in &list {
                    if has_target_dur && duration_delta(item, duration_secs) > 12.0 {
                        continue;
                    }
                    if let Some(state) = interpret_lrclib_ref(item) {
                        return state;
                    }
                }
                // Pass 3: fallback to any synced or plain result if no duration-close match existed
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
    interpret_lrclib_ref(&data)
}

fn interpret_lrclib_ref(data: &LrcLibResponse) -> Option<LyricsState> {
    if data.instrumental == Some(true) {
        return Some(LyricsState::Instrumental);
    }
    if let Some(ref synced) = data.synced_lyrics {
        let lines = parse_lrc(synced);
        if !lines.is_empty() {
            return Some(LyricsState::Synced(lines));
        }
    }
    if let Some(ref plain) = data.plain_lyrics {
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
                    rest = rest[end + 1..].trim_start();
                } else if timestamps.is_empty() {
                    // Metadata tag at line start (e.g. [ti:...], [ar:...]) — skip
                    rest = rest[end + 1..].trim_start();
                } else {
                    // Bracketed text after timestamps (e.g. [00:10.50] [Chorus]) — keep as lyric text!
                    break;
                }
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
    if !minutes.is_finite() || !seconds.is_finite() || minutes < 0.0 || seconds < 0.0 {
        return None;
    }
    let total = minutes * 60.0 + seconds;
    total.is_finite().then_some(total)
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
            if idx > 0 {
                s.truncate(idx);
            }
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

fn clean_artist_full(artist: &str) -> String {
    artist.replace(" - Topic", "").trim().to_string()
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
