use crate::auth::{compute_authorization_header, compute_authorization_header_for_origin};
use crate::models::{
    AccountSession, ArtistDetail, ArtistRef, AudioStreamCandidate, CollectionDetail, ExploreData,
    LibraryData, LyricsState, MediaItem, MoodChip, SearchFilter, Shelf, Track, parse_duration_text,
};
use reqwest::Client;
use serde_json::{Value, json};
use std::collections::HashSet;
use std::sync::Mutex;

const WEB_REMIX_CLIENT_VERSION: &str = "1.20261101.01.00";
const WEB_USER_AGENT: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

const ANDROID_CLIENT_VERSION: &str = "20.10.38";
const ANDROID_USER_AGENT: &str =
    "com.google.android.youtube/20.10.38 (Linux; U; Android 14) gzip";

const ANDROID_MUSIC_CLIENT_VERSION: &str = "7.21.50";
const ANDROID_MUSIC_USER_AGENT: &str =
    "com.google.android.apps.youtube.music/7.21.50 (Linux; U; Android 14) gzip";

const ANDROID_VR_CLIENT_VERSION: &str = "1.65.10";
const ANDROID_VR_USER_AGENT: &str =
    "com.google.android.apps.youtube.vr.oculus/1.65.10 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip";

const VISIONOS_CLIENT_VERSION: &str = "1.02";
const VISIONOS_USER_AGENT: &str =
    "Mozilla/5.0 (Macintosh; Intel Mac OS X 15_7_3) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15";

const TV_EMBEDDED_USER_AGENT: &str =
    "Mozilla/5.0 (ChromiumStylePlatform) Cobalt/Version";
const YT_WWW_ORIGIN: &str = "https://www.youtube.com";

static CACHED_VISITOR_DATA: Mutex<Option<String>> = Mutex::new(None);

fn apply_web_remix_auth_headers(
    req: reqwest::RequestBuilder,
    session: Option<&AccountSession>,
    visitor_data: Option<&str>,
) -> reqwest::RequestBuilder {
    let mut r = req
        .header("User-Agent", WEB_USER_AGENT)
        .header("Origin", "https://music.youtube.com")
        .header("Referer", "https://music.youtube.com/")
        .header("X-YouTube-Client-Name", "67")
        .header("X-YouTube-Client-Version", WEB_REMIX_CLIENT_VERSION);

    if let Some(vd) = visitor_data {
        if !vd.is_empty() {
            r = r.header("X-Goog-Visitor-Id", vd);
        }
    }
    if let Some(s) = session {
        r = r
            .header("Cookie", &s.cookie)
            .header("Authorization", compute_authorization_header(&s.cookie, &s.sapisid))
            .header("X-Origin", "https://music.youtube.com")
            .header("X-Goog-AuthUser", "0");
    }
    r
}

fn apply_web_remix_headers(
    req: reqwest::RequestBuilder,
    session: Option<&AccountSession>,
    visitor_data: Option<&str>,
) -> reqwest::RequestBuilder {
    apply_web_remix_auth_headers(req.header("Content-Type", "application/json"), session, visitor_data)
}

pub fn resolve_youtube_hl(lang: &str) -> &'static str {
    let normalized = lang.trim().replace('_', "-").to_ascii_lowercase();
    if normalized.starts_with("zh") {
        if normalized.contains("hant")
            || normalized.contains("-tw")
            || normalized.contains("-hk")
            || normalized.contains("-mo")
        {
            return "zh-TW";
        }
        return "zh-CN";
    }
    let primary = normalized.split('-').next().unwrap_or("en");
    match primary {
        "en" => "en",
        "es" => "es",
        "pt" => "pt",
        "fr" => "fr",
        "de" => "de",
        "it" => "it",
        "ja" => "ja",
        "ko" => "ko",
        "ru" => "ru",
        "ar" => "ar",
        "hi" => "hi",
        "tr" => "tr",
        "pl" => "pl",
        "nl" => "nl",
        "id" => "id",
        "vi" => "vi",
        "th" => "th",
        "uk" => "uk",
        _ => "en",
    }
}

fn web_remix_context(lang: &str, visitor_data: Option<&str>) -> Value {
    web_remix_context_for(lang, visitor_data, false)
}

fn web_remix_context_for(lang: &str, visitor_data: Option<&str>, signed_in: bool) -> Value {
    let hl = resolve_youtube_hl(lang);
    let mut client = json!({
        "clientName": "WEB_REMIX",
        "clientVersion": WEB_REMIX_CLIENT_VERSION,
        "hl": hl
    });
    // Only default to US region when logged out; signed-in accounts should use Google's own
    // account region & personalization profile instead of forcing US generic charts.
    if !signed_in {
        client["gl"] = Value::String("US".into());
    }
    if let Some(vd) = visitor_data {
        if !vd.is_empty() {
            client["visitorData"] = Value::String(vd.to_string());
        }
    }
    json!({ "client": client })
}

pub async fn warm_visitor_data(client: &Client) {
    let _ = get_visitor_data(client).await;
}

async fn refresh_visitor_data(client: &Client) -> String {
    if let Ok(mut guard) = CACHED_VISITOR_DATA.lock() {
        *guard = None;
    }
    get_visitor_data(client).await
}

async fn get_visitor_data(client: &Client) -> String {
    if let Ok(guard) = CACHED_VISITOR_DATA.lock() {
        if let Some(ref v) = *guard {
            return v.clone();
        }
    }
    let body = json!({ "context": web_remix_context("en", None) });
    if let Ok(resp) = client
        .post("https://music.youtube.com/youtubei/v1/visitor_id?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", WEB_USER_AGENT)
        .json(&body)
        .send()
        .await
    {
        if let Ok(data) = resp.json::<Value>().await {
            if let Some(vd) = data
                .pointer("/responseContext/visitorData")
                .and_then(|v| v.as_str())
            {
                if let Ok(mut guard) = CACHED_VISITOR_DATA.lock() {
                    *guard = Some(vd.to_string());
                }
                return vd.to_string();
            }
        }
    }
    String::new()
}

const FEATURED_PLAYLISTS_PARAMS: &str = "EgeKAQQoADgBagwQDhAKEAMQBRAJECQ%3D";

pub(crate) fn extract_music_video_type(node: &Value) -> Option<&str> {
    node.pointer("/title/runs/0/navigationEndpoint/watchEndpoint/watchEndpointMusicSupportedConfigs/watchEndpointMusicConfig/musicVideoType")
        .or_else(|| node.pointer("/onTap/watchEndpoint/watchEndpointMusicSupportedConfigs/watchEndpointMusicConfig/musicVideoType"))
        .or_else(|| node.pointer("/navigationEndpoint/watchEndpoint/watchEndpointMusicSupportedConfigs/watchEndpointMusicConfig/musicVideoType"))
        .or_else(|| node.pointer("/overlay/musicItemThumbnailOverlayRenderer/content/musicPlayButtonRenderer/playNavigationEndpoint/watchEndpoint/watchEndpointMusicSupportedConfigs/watchEndpointMusicConfig/musicVideoType"))
        .or_else(|| node.pointer("/flexColumns/0/musicResponsiveListItemFlexColumnRenderer/text/runs/0/navigationEndpoint/watchEndpoint/watchEndpointMusicSupportedConfigs/watchEndpointMusicConfig/musicVideoType"))
        .or_else(|| node.pointer("/buttons/0/buttonRenderer/command/watchEndpoint/watchEndpointMusicSupportedConfigs/watchEndpointMusicConfig/musicVideoType"))
        .and_then(|v| v.as_str())
}

pub(crate) fn is_official_music_playlist_id(browse_id: &str) -> bool {
    browse_id.starts_with("VLRDCLAK") || browse_id.starts_with("RDCLAK")
}

/// Computes the music-first priority tier for a search item so official YouTube Music tracks (ATV),
/// official artists, official albums, and curated music playlists always lead results while
/// regular YouTube music videos (OMV) and user-generated uploads (UGC) stay available lower down.
pub(crate) fn search_result_priority_tier(
    filter: SearchFilter,
    item_kind: Option<&str>,
    browse_id: Option<&str>,
    music_video_type: Option<&str>,
    is_top_card: bool,
) -> u8 {
    let kind = item_kind.unwrap_or(if browse_id.is_some() { "" } else { "song" });
    let mvt = music_video_type.unwrap_or("");
    let is_atv = mvt == "MUSIC_VIDEO_TYPE_ATV";
    let is_omv = mvt == "MUSIC_VIDEO_TYPE_OMV" || mvt == "MUSIC_VIDEO_TYPE_OFFICIAL_SOURCE_MUSIC";
    let is_featured_playlist = kind == "playlist"
        && browse_id.map(is_official_music_playlist_id).unwrap_or(false);

    match filter {
        SearchFilter::Songs => {
            if is_atv {
                0
            } else if is_omv {
                1
            } else {
                2
            }
        }
        SearchFilter::Playlists => {
            if is_featured_playlist { 0 } else { 1 }
        }
        SearchFilter::Artists | SearchFilter::Albums => {
            if is_top_card { 0 } else { 1 }
        }
        SearchFilter::All => {
            // Only grant Top-Result Tier 0 when the card is genuine YouTube Music content
            // (official ATV song, artist, album, or curated music playlist — NOT a random OMV/UGC video!)
            if is_top_card && (is_atv || matches!(kind, "artist" | "album") || is_featured_playlist) {
                return 0;
            }
            match kind {
                "artist" => 1,
                "album" => 2,
                "playlist" => if is_featured_playlist { 2 } else { 3 },
                _ => {
                    if is_atv {
                        1
                    } else if is_omv {
                        4
                    } else {
                        5
                    }
                }
            }
        }
    }
}

async fn search_single_request(
    client: &Client,
    query: &str,
    filter: SearchFilter,
    params_override: Option<&str>,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<(u8, Track)>, String> {
    let mut body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "query": query,
    });
    if let Some(params) = params_override.or_else(|| filter.innertube_params()) {
        body["params"] = Value::String(params.to_string());
    }

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/search?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Network error while searching: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music returned HTTP {}", resp.status()));
    }

    let json: Value = resp
        .json()
        .await
        .map_err(|e| format!("Failed to read search response: {e}"))?;

    let mut ranked_tracks: Vec<(u8, Track)> = Vec::new();
    let mut seen_ids = HashSet::new();

    if let Some(tabs) = json
        .pointer("/contents/tabbedSearchResultsRenderer/tabs")
        .and_then(|v| v.as_array())
    {
        for tab in tabs {
            let Some(sections) = tab
                .pointer("/tabRenderer/content/sectionListRenderer/contents")
                .and_then(|v| v.as_array())
            else {
                continue;
            };

            let allow_browsable = matches!(
                filter,
                SearchFilter::All | SearchFilter::Artists | SearchFilter::Albums | SearchFilter::Playlists
            );
            let prefer_browsable = matches!(
                filter,
                SearchFilter::Artists | SearchFilter::Albums | SearchFilter::Playlists
            );

            let matches_filter = |track: &Track| -> bool {
                let kind = track.item_kind.as_deref().unwrap_or(if track.browse_id.is_some() { "" } else { "song" });
                match filter {
                    SearchFilter::All => true,
                    SearchFilter::Songs => !track.video_id.is_empty() && track.browse_id.is_none(),
                    SearchFilter::Artists => kind == "artist",
                    SearchFilter::Albums => kind == "album",
                    SearchFilter::Playlists => kind == "playlist",
                }
            };

            let parse_search_row = |r: &Value| -> Option<(u8, Track)> {
                let mvt = extract_music_video_type(r);
                if mvt == Some("MUSIC_VIDEO_TYPE_PODCAST_EPISODE") {
                    return None;
                }
                let parsed = if prefer_browsable || allow_browsable {
                    parse_browsable_search_item(r).or_else(|| parse_responsive_item(r))
                } else {
                    parse_responsive_item(r)
                };
                let track = parsed.filter(|t| matches_filter(t))?;
                let tier = search_result_priority_tier(
                    filter,
                    track.item_kind.as_deref(),
                    track.browse_id.as_deref(),
                    mvt,
                    false,
                );
                Some((tier, track))
            };

            let push_unique = |tier: u8, track: Track, out: &mut Vec<(u8, Track)>, seen: &mut HashSet<String>| {
                let key = track
                    .browse_id
                    .clone()
                    .unwrap_or_else(|| track.video_id.clone());
                if !key.is_empty() && seen.insert(key) {
                    out.push((tier, track));
                }
            };

            fn collect_search_nodes(
                node: &Value,
                filter: SearchFilter,
                out: &mut Vec<(u8, Track)>,
                seen: &mut HashSet<String>,
                parse_row: &dyn Fn(&Value) -> Option<(u8, Track)>,
                matches_filter: &dyn Fn(&Track) -> bool,
                push_unique: &dyn Fn(u8, Track, &mut Vec<(u8, Track)>, &mut HashSet<String>),
            ) {
                if let Some(card) = node.get("musicCardShelfRenderer") {
                    let mvt = extract_music_video_type(card);
                    if mvt != Some("MUSIC_VIDEO_TYPE_PODCAST_EPISODE") {
                        if let Some(track) = parse_card_shelf(card).filter(|t| matches_filter(t)) {
                            let tier = search_result_priority_tier(
                                filter,
                                track.item_kind.as_deref(),
                                track.browse_id.as_deref(),
                                mvt,
                                true,
                            );
                            push_unique(tier, track, out, seen);
                        }
                    }
                    if let Some(contents) = card.get("contents").and_then(|v| v.as_array()) {
                        for child in contents {
                            collect_search_nodes(child, filter, out, seen, parse_row, matches_filter, push_unique);
                        }
                    }
                }
                if let Some(r) = node.get("musicResponsiveListItemRenderer") {
                    if let Some((tier, track)) = parse_row(r) {
                        push_unique(tier, track, out, seen);
                    }
                }
                if let Some(shelf) = node.get("musicShelfRenderer") {
                    if let Some(contents) = shelf.get("contents").and_then(|v| v.as_array()) {
                        for child in contents {
                            collect_search_nodes(child, filter, out, seen, parse_row, matches_filter, push_unique);
                        }
                    }
                }
                if let Some(item_sec) = node.get("itemSectionRenderer") {
                    if let Some(contents) = item_sec.get("contents").and_then(|v| v.as_array()) {
                        for child in contents {
                            collect_search_nodes(child, filter, out, seen, parse_row, matches_filter, push_unique);
                        }
                    }
                }
                if let Some(carousel) = node.get("musicCarouselShelfRenderer") {
                    if let Some(contents) = carousel.get("contents").and_then(|v| v.as_array()) {
                        for child in contents {
                            collect_search_nodes(child, filter, out, seen, parse_row, matches_filter, push_unique);
                        }
                    }
                }
                if let Some(grid) = node.get("gridRenderer") {
                    if let Some(items) = grid.get("items").and_then(|v| v.as_array()) {
                        for child in items {
                            collect_search_nodes(child, filter, out, seen, parse_row, matches_filter, push_unique);
                        }
                    }
                }
            }

            for section in sections {
                collect_search_nodes(
                    section,
                    filter,
                    &mut ranked_tracks,
                    &mut seen_ids,
                    &parse_search_row,
                    &matches_filter,
                    &push_unique,
                );
            }
        }
    }

    Ok(ranked_tracks)
}

pub async fn search(
    client: &Client,
    query: &str,
    filter: SearchFilter,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Track>, String> {
    if filter == SearchFilter::Playlists {
        // Query official curated YouTube Music playlists AND community playlists concurrently,
        // placing real music-curated playlists (RDCLAK / Featured) first while keeping community playlists below.
        let (featured_res, community_res) = tokio::join!(
            search_single_request(client, query, filter, Some(FEATURED_PLAYLISTS_PARAMS), lang, session),
            search_single_request(client, query, filter, None, lang, session),
        );

        let mut merged_ranked: Vec<(u8, Track)> = Vec::new();
        let mut seen = HashSet::new();
        let normalize_pl_key = |t: &Track| -> String {
            let raw = t.browse_id.as_deref().unwrap_or(&t.video_id);
            raw.strip_prefix("VL").unwrap_or(raw).to_string()
        };
        if let Ok(featured) = featured_res {
            for (tier, t) in featured {
                let key = normalize_pl_key(&t);
                if !key.is_empty() && seen.insert(key) {
                    merged_ranked.push((tier, t));
                }
            }
        }
        match community_res {
            Ok(community) => {
                for (tier, t) in community {
                    let key = normalize_pl_key(&t);
                    if !key.is_empty() && seen.insert(key) {
                        // Place community playlists after official featured playlists within priority ordering
                        merged_ranked.push((tier.saturating_add(10), t));
                    }
                }
            }
            Err(e) if merged_ranked.is_empty() => return Err(e),
            Err(_) => {}
        }
        merged_ranked.sort_by_key(|(tier, _)| *tier);
        return Ok(merged_ranked.into_iter().map(|(_, t)| t).collect());
    }

    let mut ranked = search_single_request(client, query, filter, None, lang, session).await?;
    // Rust's slice::sort_by_key is a stable sort: preserves YouTube Music relevance order within every tier!
    ranked.sort_by_key(|(tier, _)| *tier);
    Ok(ranked.into_iter().map(|(_, track)| track).collect())
}

pub(crate) fn parse_search_suggestions_json(json: &Value) -> Vec<Track> {
    let mut ranked: Vec<(u8, Track)> = Vec::new();
    let mut seen = HashSet::new();

    if let Some(sections) = json.get("contents").and_then(|v| v.as_array()) {
        for section in sections {
            let Some(items) = section
                .pointer("/searchSuggestionsSectionRenderer/contents")
                .and_then(|v| v.as_array())
            else {
                continue;
            };
            for item in items {
                let Some(r) = item.get("musicResponsiveListItemRenderer") else {
                    continue;
                };
                let mvt = extract_music_video_type(r);
                if mvt == Some("MUSIC_VIDEO_TYPE_PODCAST_EPISODE") {
                    continue;
                }
                let Some(track) = parse_browsable_search_item(r).or_else(|| parse_responsive_item(r)) else {
                    continue;
                };
                let key = track
                    .browse_id
                    .clone()
                    .unwrap_or_else(|| track.video_id.clone());
                if !key.is_empty() && seen.insert(key) {
                    let tier = search_result_priority_tier(
                        SearchFilter::All,
                        track.item_kind.as_deref(),
                        track.browse_id.as_deref(),
                        mvt,
                        false,
                    );
                    ranked.push((tier, track));
                }
            }
        }
    }

    ranked.sort_by_key(|(tier, _)| *tier);
    ranked.into_iter().map(|(_, t)| t).collect()
}

/// Fast (~120ms) live autocomplete suggestions using YouTube Music's lightweight
/// `/music/get_search_suggestions` endpoint, falling back to full `search` only if no rich
/// music entities (artists, songs, albums, playlists) are returned.
pub async fn search_suggestions(
    client: &Client,
    query: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Track>, String> {
    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "input": query,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/music/get_search_suggestions?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await;

    if let Ok(r) = resp {
        if r.status().is_success() {
            if let Ok(json) = r.json::<Value>().await {
                let entities = parse_search_suggestions_json(&json);
                if !entities.is_empty() {
                    return Ok(entities);
                }
            }
        }
    }

    // Fallback for niche/long queries where get_search_suggestions only returns text completions
    search(client, query, SearchFilter::All, lang, session).await
}

/// Loads rich, varied Home shelves across page 1 + up to 2 continuation pages (typically 7-10 shelves).
pub async fn get_home(
    client: &Client,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Shelf>, String> {
    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "browseId": "FEmusic_home",
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to load Home: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music returned HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Failed to read Home response: {e}"))?;

    let vd = data
        .pointer("/responseContext/visitorData")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();

    let mut shelves = Vec::new();
    let mut moods = Vec::new();
    extract_shelves_and_moods(&data, &mut shelves, &mut moods);

    // Fetch 2 continuation pages so Home is rich and varied (not just 1-2 shelves!)
    let mut next_cont = find_continuation(&data);
    for _ in 0..2 {
        let Some(cont) = next_cont.take() else { break };
        let enc = urlencoding::encode(&cont);
        let url = format!(
            "https://music.youtube.com/youtubei/v1/browse?ctoken={enc}&continuation={enc}&type=next&prettyPrint=false"
        );
        let cont_body = json!({
            "context": web_remix_context_for(lang, Some(&vd), session.is_some()),
        });
        let Ok(cresp) = apply_web_remix_headers(client.post(&url), session, Some(&vd))
            .json(&cont_body)
            .send()
            .await
        else {
            break;
        };
        if !cresp.status().is_success() {
            break;
        }
        let Ok(cdata) = cresp.json::<Value>().await else {
            break;
        };
        extract_shelves_and_moods(&cdata, &mut shelves, &mut moods);
        next_cont = find_continuation(&cdata);
    }

    // Deduplicate shelves with same title
    let mut unique_shelves = Vec::new();
    let mut seen_titles = HashSet::new();
    for s in shelves {
        if !s.items.is_empty() && seen_titles.insert(s.title.clone()) {
            unique_shelves.push(s);
        }
    }

    Ok(unique_shelves)
}

pub async fn get_explore(
    client: &Client,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<ExploreData, String> {
    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "browseId": "FEmusic_explore",
    });

    let mut resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to load Explore: {e}"))?;

    // Retry once on transient YouTube Music 503/502 backend hiccups
    if resp.status().as_u16() == 503 || resp.status().as_u16() == 502 {
        tokio::time::sleep(std::time::Duration::from_millis(350)).await;
        if let Ok(retry_resp) = apply_web_remix_headers(
            client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
            session,
            None,
        )
        .json(&body)
        .send()
        .await
        {
            resp = retry_resp;
        }
    }

    if !resp.status().is_success() {
        return Err(format!("Explore returned HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Failed to parse Explore response: {e}"))?;

    let mut moods = Vec::new();
    let mut shelves = Vec::new();
    extract_shelves_and_moods(&data, &mut shelves, &mut moods);

    let need_moods = moods.len() < 8;
    let need_charts = shelves.len() < 4;

    if need_moods || need_charts {
        let mg_fut = async {
            if !need_moods {
                return None;
            }
            let mg_body = json!({
                "context": web_remix_context_for(lang, None, session.is_some()),
                "browseId": "FEmusic_moods_and_genres",
            });
            let resp = apply_web_remix_headers(
                client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
                session,
                None,
            )
            .json(&mg_body)
            .send()
            .await
            .ok()?;
            if !resp.status().is_success() {
                return None;
            }
            resp.json::<Value>().await.ok()
        };

        let ch_fut = async {
            if !need_charts {
                return None;
            }
            let ch_body = json!({
                "context": web_remix_context_for(lang, None, session.is_some()),
                "browseId": "FEmusic_charts",
            });
            let resp = apply_web_remix_headers(
                client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
                session,
                None,
            )
            .json(&ch_body)
            .send()
            .await
            .ok()?;
            if !resp.status().is_success() {
                return None;
            }
            resp.json::<Value>().await.ok()
        };

        let (mg_opt, ch_opt) = tokio::join!(mg_fut, ch_fut);
        if let Some(mg_data) = mg_opt {
            let mut extra = Vec::new();
            extract_shelves_and_moods(&mg_data, &mut extra, &mut moods);
        }
        if let Some(ch_data) = ch_opt {
            let mut existing_titles: HashSet<String> = shelves
                .iter()
                .map(|s| s.title.trim().to_lowercase())
                .collect();
            let mut chart_shelves = Vec::new();
            let mut dummy_moods = Vec::new();
            extract_shelves_and_moods(&ch_data, &mut chart_shelves, &mut dummy_moods);
            for s in chart_shelves {
                if existing_titles.insert(s.title.trim().to_lowercase()) {
                    shelves.push(s);
                }
            }
        }
    }

    moods.truncate(20);
    Ok(ExploreData { moods, shelves })
}

/// Fetches the signed-in user's full YouTube Music library:
/// Playlists, All Library Songs (`FEmusic_liked_videos`), Albums, Artists, Liked Music (`VLLM`), and Uploads!
pub async fn get_library(
    client: &Client,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<LibraryData, String> {
    if session.is_none() {
        return Ok(LibraryData {
            playlists: Vec::new(),
            albums: Vec::new(),
            liked_tracks: Vec::new(),
            uploaded_tracks: Vec::new(),
            songs: Vec::new(),
            artists: Vec::new(),
        });
    }

    // Fetch ALL 6 YouTube Music library sections in parallel (0 extra round-trips!)
    let (pl_res, alb_res, liked_res, songs_res, uploads_res, track_artists_res, sub_artists_res) = tokio::join!(
        browse_media_items(client, "FEmusic_liked_playlists", lang, session),
        browse_media_items(client, "FEmusic_liked_albums", lang, session),
        get_collection(client, "VLLM", lang, session),
        get_collection(client, "FEmusic_liked_videos", lang, session),
        get_collection(client, "FEmusic_library_privately_owned_tracks", lang, session),
        browse_library_artists(client, "FEmusic_library_corpus_track_artists", lang, session),
        browse_library_artists(client, "FEmusic_library_corpus_artists", lang, session),
    );

    let playlists = pl_res.unwrap_or_default();
    let albums = alb_res.unwrap_or_default();
    let mut liked_tracks = liked_res.map(|c| c.tracks).unwrap_or_default();
    let mut songs = songs_res.map(|c| c.tracks).unwrap_or_default();
    let uploaded_tracks = uploads_res.map(|c| c.tracks).unwrap_or_default();

    // Keep Songs and Liked Music resilient across account layouts:
    if liked_tracks.is_empty() && !songs.is_empty() {
        liked_tracks = songs.clone();
    }
    if songs.is_empty() && !liked_tracks.is_empty() {
        songs = liked_tracks.clone();
    }

    // Merge library track artists + subscribed artists (deduplicated by normalized UC channel ID)
    let mut artists = Vec::new();
    let mut seen_artists = HashSet::new();
    for artist in track_artists_res
        .unwrap_or_default()
        .into_iter()
        .chain(sub_artists_res.unwrap_or_default().into_iter())
    {
        let key = if !artist.browse_id.is_empty() {
            artist.browse_id.clone()
        } else {
            artist.title.to_lowercase()
        };
        if !key.is_empty() && seen_artists.insert(key) {
            artists.push(artist);
        }
    }

    Ok(LibraryData {
        playlists,
        albums,
        liked_tracks,
        uploaded_tracks,
        songs,
        artists,
    })
}

/// Fetches Library Artists (`FEmusic_library_corpus_track_artists` / `FEmusic_library_corpus_artists`),
/// supporting both `musicResponsiveListItemRenderer` rows and `musicTwoRowItemRenderer` cards.
async fn browse_library_artists(
    client: &Client,
    browse_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<MediaItem>, String> {
    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "browseId": browse_id,
    });
    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Network error: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("HTTP {}", resp.status()));
    }
    let data: Value = resp.json().await.map_err(|e| format!("JSON: {e}"))?;

    let mut items = Vec::new();
    let mut seen = HashSet::new();
    collect_library_artists_recursive(&data, &mut items, &mut seen);
    Ok(items)
}

pub(crate) fn normalize_library_artist_browse_id(raw: &str) -> String {
    let trimmed = raw.trim();
    if let Some(stripped) = trimmed.strip_prefix("MPLA") {
        if stripped.starts_with("UC") {
            return stripped.to_string();
        }
    }
    trimmed.to_string()
}

pub(crate) fn parse_library_artist_responsive_item(item: &Value) -> Option<MediaItem> {
    let raw_bid = item
        .pointer("/navigationEndpoint/browseEndpoint/browseId")
        .or_else(|| {
            item.pointer("/flexColumns/0/musicResponsiveListItemFlexColumnRenderer/text/runs/0/navigationEndpoint/browseEndpoint/browseId")
        })
        .and_then(|v| v.as_str())?;
    let bid = normalize_library_artist_browse_id(raw_bid);
    if bid.is_empty() {
        return None;
    }

    let cols = item.get("flexColumns").and_then(|v| v.as_array())?;
    let title = cols
        .first()
        .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
        .and_then(|v| runs_text(Some(v)))?;
    if title.is_empty() {
        return None;
    }
    let subtitle = cols
        .get(1)
        .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
        .and_then(|v| runs_text(Some(v)))
        .unwrap_or_default();

    let (thumb, hi_res) =
        extract_thumbnails(item.pointer("/thumbnail/musicThumbnailRenderer/thumbnail"));

    Some(MediaItem {
        kind: "artist".to_string(),
        video_id: String::new(),
        browse_id: bid.clone(),
        artist_browse_id: Some(bid),
        album_browse_id: None,
        artists: Vec::new(),
        artist: title.clone(),
        title,
        subtitle,
        duration_secs: 0.0,
        duration_text: String::new(),
        thumbnail_url: thumb,
        high_res_thumbnail_url: hi_res,
        is_explicit: false,
    })
}

fn collect_library_artists_recursive(
    val: &Value,
    items: &mut Vec<MediaItem>,
    seen: &mut HashSet<String>,
) {
    match val {
        Value::Object(map) => {
            if let Some(r) = map.get("musicResponsiveListItemRenderer") {
                if let Some(mi) = parse_library_artist_responsive_item(r) {
                    if seen.insert(mi.browse_id.clone()) {
                        items.push(mi);
                    }
                }
                return;
            }
            if let Some(r) = map.get("musicTwoRowItemRenderer") {
                if let Some(mut mi) = parse_two_row_media_item(r) {
                    mi.browse_id = normalize_library_artist_browse_id(&mi.browse_id);
                    if !mi.browse_id.is_empty() && seen.insert(mi.browse_id.clone()) {
                        mi.kind = "artist".to_string();
                        items.push(mi);
                    }
                }
                return;
            }
            for v in map.values() {
                collect_library_artists_recursive(v, items, seen);
            }
        }
        Value::Array(arr) => {
            for v in arr {
                collect_library_artists_recursive(v, items, seen);
            }
        }
        _ => {}
    }
}

async fn browse_media_items(
    client: &Client,
    browse_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<MediaItem>, String> {
    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "browseId": browse_id,
    });
    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Network error: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("HTTP {}", resp.status()));
    }
    let data: Value = resp.json().await.map_err(|e| format!("JSON: {e}"))?;

    let mut items = Vec::new();
    let mut seen = HashSet::new();
    collect_grid_media_items(&data, &mut items, &mut seen);
    Ok(items)
}

/// Loads any Playlist (`VL...` / `PL...` / `RDCLAK...`) or Album (`MPREb_...`) with all its tracks.
pub async fn get_collection(
    client: &Client,
    browse_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<CollectionDetail, String> {
    let trimmed_bid = browse_id.trim();
    let normalized_id = if trimmed_bid.starts_with("PL")
        || trimmed_bid.starts_with("RDCLAK")
        || trimmed_bid.starts_with("OLAK")
        || trimmed_bid.starts_with("RDAMVM")
        || trimmed_bid.starts_with("RDTMAK")
        || trimmed_bid.starts_with("UU")
        || trimmed_bid.starts_with("LL")
        || trimmed_bid == "LM"
    {
        format!("VL{trimmed_bid}")
    } else {
        trimmed_bid.to_string()
    };

    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "browseId": normalized_id,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to open collection: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music returned HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Failed to parse collection: {e}"))?;

    // Extract header (supports both musicResponsiveHeaderRenderer and musicDetailHeaderRenderer)
    let mut title = String::new();
    let mut subtitle = String::new();
    let mut thumbnail_url = String::new();
    let mut header_artist = String::new();
    let mut header_artist_browse_id: Option<String> = None;
    extract_collection_header(
        &data,
        &mut title,
        &mut subtitle,
        &mut thumbnail_url,
        &mut header_artist,
        &mut header_artist_browse_id,
    );

    let is_album = normalized_id.starts_with("MPREb");
    let album_bid_opt = if is_album { Some(normalized_id.as_str()) } else { None };
    let fallback_album_name = if is_album { title.as_str() } else { "" };

    let mut tracks = Vec::new();
    let mut seen = HashSet::new();

    // Playlists put their actual items inside `musicPlaylistShelfRenderer` — reading ONLY that shelf
    // prevents YouTube Music's bottom "Suggestions" shelf from polluting the user's own playlist!
    let playlist_shelf = find_object_by_key(&data, "musicPlaylistShelfRenderer");
    let mut next_cont = if let Some(shelf) = playlist_shelf {
        collect_tracks_recursive(
            shelf,
            &mut tracks,
            &mut seen,
            fallback_album_name,
            &thumbnail_url,
            &header_artist,
            header_artist_browse_id.as_deref(),
            album_bid_opt,
        );
        find_continuation(shelf)
    } else {
        collect_tracks_recursive(
            &data,
            &mut tracks,
            &mut seen,
            fallback_album_name,
            &thumbnail_url,
            &header_artist,
            header_artist_browse_id.as_deref(),
            album_bid_opt,
        );
        find_object_by_key(&data, "musicShelfRenderer").and_then(find_continuation)
    };

    // Load continuation pages (up to 6 for Library Songs / Liked Songs / Uploads so large libraries load completely)
    let max_cont_pages = match normalized_id.as_str() {
        "FEmusic_liked_videos" | "VLLM" | "FEmusic_library_privately_owned_tracks" => 6,
        _ => 2,
    };
    let vd = data
        .pointer("/responseContext/visitorData")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    for _ in 0..max_cont_pages {
        let Some(cont) = next_cont.take() else { break };
        let enc = urlencoding::encode(&cont);
        let url = format!(
            "https://music.youtube.com/youtubei/v1/browse?ctoken={enc}&continuation={enc}&type=next&prettyPrint=false"
        );
        let cont_body = json!({ "context": web_remix_context_for(lang, Some(&vd), session.is_some()) });
        let Ok(cresp) = apply_web_remix_headers(client.post(&url), session, Some(&vd))
            .json(&cont_body)
            .send()
            .await
        else {
            break;
        };
        if !cresp.status().is_success() {
            break;
        }
        let Ok(cdata) = cresp.json::<Value>().await else {
            break;
        };
        let cont_scope = find_object_by_key(&cdata, "musicPlaylistShelfContinuation")
            .or_else(|| find_object_by_key(&cdata, "musicShelfContinuation"))
            .unwrap_or(&cdata);
        collect_tracks_recursive(
            cont_scope,
            &mut tracks,
            &mut seen,
            fallback_album_name,
            &thumbnail_url,
            &header_artist,
            header_artist_browse_id.as_deref(),
            album_bid_opt,
        );
        next_cont = find_continuation(cont_scope);
    }

    if title.is_empty() {
        title = "Playlist".into();
    }

    let playlist_id = normalized_id
        .strip_prefix("VL")
        .unwrap_or(&normalized_id)
        .to_string();
    let is_editable = is_collection_editable_value(&data, &playlist_id, session.is_some());
    let (audio_playlist_id, is_saved_to_library) = if is_album {
        extract_album_library_info(&data)
    } else {
        (None, false)
    };

    Ok(CollectionDetail {
        playlist_id,
        is_editable,
        is_album,
        audio_playlist_id,
        is_saved_to_library,
        title,
        subtitle,
        thumbnail_url,
        tracks,
    })
}

/// Extracts an album's audio playlist ID (`OLAK5uy_...`) and whether it is currently saved in Library
/// from its header (`musicResponsiveHeaderRenderer` / `musicDetailHeaderRenderer`), falling back to the
/// first `OLAK5uy_` playlist ID in the album shelf if needed.
pub fn extract_album_library_info(data: &Value) -> (Option<String>, bool) {
    let mut audio_pid: Option<String> = None;
    let mut is_saved = false;

    fn scan_header(val: &Value, audio_pid: &mut Option<String>, is_saved: &mut bool) {
        match val {
            Value::Object(map) => {
                if let Some(tb) = map.get("toggleButtonRenderer") {
                    let def_icon = tb
                        .pointer("/defaultIcon/iconType")
                        .and_then(|v| v.as_str())
                        .unwrap_or("");
                    let tog_icon = tb
                        .pointer("/toggledIcon/iconType")
                        .and_then(|v| v.as_str())
                        .unwrap_or("");
                    let is_lib_toggle = matches!(
                        def_icon,
                        "BOOKMARK_BORDER" | "LIBRARY_ADD" | "BOOKMARK" | "LIBRARY_SAVED"
                    ) || matches!(
                        tog_icon,
                        "BOOKMARK" | "LIBRARY_SAVED" | "BOOKMARK_BORDER" | "LIBRARY_ADD"
                    );
                    if is_lib_toggle {
                        if let Some(t) = tb.get("isToggled").and_then(|v| v.as_bool()) {
                            let default_is_saved =
                                matches!(def_icon, "BOOKMARK" | "LIBRARY_SAVED");
                            *is_saved = if default_is_saved { !t } else { t };
                        }
                        for ptr in [
                            "/defaultServiceEndpoint/likeEndpoint/target/playlistId",
                            "/toggledServiceEndpoint/likeEndpoint/target/playlistId",
                        ] {
                            if audio_pid.is_none() {
                                if let Some(pid) = tb.pointer(ptr).and_then(|v| v.as_str()) {
                                    if !pid.is_empty() {
                                        *audio_pid = Some(pid.to_string());
                                    }
                                }
                            }
                        }
                    }
                }
                if audio_pid.is_none() {
                    if let Some(pid) = map.get("playlistId").and_then(|v| v.as_str()) {
                        if pid.starts_with("OLAK5uy_") {
                            *audio_pid = Some(pid.to_string());
                        }
                    }
                }
                for v in map.values() {
                    scan_header(v, audio_pid, is_saved);
                }
            }
            Value::Array(arr) => {
                for v in arr {
                    scan_header(v, audio_pid, is_saved);
                }
            }
            _ => {}
        }
    }

    if let Some(hdr) = find_object_by_key(data, "musicResponsiveHeaderRenderer")
        .or_else(|| find_object_by_key(data, "musicDetailHeaderRenderer"))
    {
        scan_header(hdr, &mut audio_pid, &mut is_saved);
    }

    if audio_pid.is_none() {
        if let Some(shelf) = find_object_by_key(data, "musicShelfRenderer") {
            let mut dummy = false;
            scan_header(shelf, &mut audio_pid, &mut dummy);
        }
    }

    (audio_pid, is_saved)
}

/// Strictly returns true ONLY for playlists owned by the signed-in user (never system playlists, mixes, or other users' playlists).
pub fn is_collection_editable(raw_json: &str, playlist_id: &str, signed_in: bool) -> bool {
    signed_in
        && !playlist_id.is_empty()
        && playlist_id != "LM"
        && !playlist_id.starts_with("RDCLAK")
        && !playlist_id.starts_with("MPREb")
        && (raw_json.contains("playlistEditorEndpoint")
            || raw_json.contains("deletePlaylistEndpoint"))
}

fn is_collection_editable_value(data: &Value, playlist_id: &str, signed_in: bool) -> bool {
    signed_in
        && !playlist_id.is_empty()
        && playlist_id != "LM"
        && !playlist_id.starts_with("RDCLAK")
        && !playlist_id.starts_with("MPREb")
        && (find_object_by_key(data, "playlistEditorEndpoint").is_some()
            || find_object_by_key(data, "deletePlaylistEndpoint").is_some())
}

async fn ensure_ytm_mutation_ok(resp: reqwest::Response, err_prefix: &str) -> Result<(), String> {
    let status = resp.status();
    if !status.is_success() {
        return Err(format!("{err_prefix} (HTTP {status})"));
    }
    let body = resp.text().await.unwrap_or_default();
    if let Ok(v) = serde_json::from_str::<Value>(&body) {
        if let Some(st) = v.get("status").and_then(|s| s.as_str()) {
            if st == "STATUS_FAILED" {
                return Err(format!("{err_prefix} ({st})"));
            }
        }
        if let Some(err_msg) = v.pointer("/error/message").and_then(|s| s.as_str()) {
            return Err(format!("{err_prefix}: {err_msg}"));
        }
    }
    Ok(())
}

pub async fn create_playlist(
    client: &Client,
    title: &str,
    description: &str,
    privacy: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<String, String> {
    let sess = session.ok_or("Sign in required to create playlists")?;
    let privacy_status = match privacy.to_uppercase().as_str() {
        "PUBLIC" => "PUBLIC",
        "UNLISTED" => "UNLISTED",
        _ => "PRIVATE",
    };

    let body = json!({
        "context": web_remix_context_for(lang, None, true),
        "title": title,
        "description": description,
        "privacyStatus": privacy_status,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/playlist/create?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to create playlist: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("Failed to create playlist (HTTP {})", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Invalid create playlist response: {e}"))?;

    let pid = data
        .get("playlistId")
        .and_then(|v| v.as_str())
        .ok_or("YouTube Music did not return a playlist ID")?;

    Ok(pid.to_string())
}

pub async fn add_to_playlist(
    client: &Client,
    playlist_id: &str,
    video_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Sign in required to edit playlists")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    let body = json!({
        "context": web_remix_context(lang, None),
        "playlistId": clean_pid,
        "actions": [{
            "action": "ACTION_ADD_VIDEO",
            "addedVideoId": video_id,
            "dedupeOption": "DEDUPE_OPTION_SKIP"
        }]
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse/edit_playlist?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to add song to playlist: {e}"))?;

    ensure_ytm_mutation_ok(resp, "Failed to add song to playlist").await
}

/// Likes or unlikes a song on YouTube Music (`/youtubei/v1/like/like` or `/youtubei/v1/like/removelike`).
pub async fn rate_song(
    client: &Client,
    video_id: &str,
    like: bool,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Sign in required to like songs")?;
    let endpoint = if like {
        "https://music.youtube.com/youtubei/v1/like/like?prettyPrint=false"
    } else {
        "https://music.youtube.com/youtubei/v1/like/removelike?prettyPrint=false"
    };

    let body = json!({
        "context": web_remix_context_for(lang, None, true),
        "target": {
            "videoId": video_id
        }
    });

    let resp = apply_web_remix_headers(client.post(endpoint), Some(sess), None)
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("Failed to update song rating: {e}"))?;

    ensure_ytm_mutation_ok(resp, "Failed to update song rating").await
}

/// Saves or removes an album/playlist in the user's YouTube Music library (`/youtubei/v1/like/like` or `/like/removelike`).
pub async fn rate_playlist(
    client: &Client,
    playlist_id: &str,
    like: bool,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Sign in required to save albums")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id).trim();
    if clean_pid.is_empty() {
        return Err("Missing album playlist ID".into());
    }
    let endpoint = if like {
        "https://music.youtube.com/youtubei/v1/like/like?prettyPrint=false"
    } else {
        "https://music.youtube.com/youtubei/v1/like/removelike?prettyPrint=false"
    };

    let body = json!({
        "context": web_remix_context_for(lang, None, true),
        "target": {
            "playlistId": clean_pid
        }
    });

    let resp = apply_web_remix_headers(client.post(endpoint), Some(sess), None)
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("Failed to update album library state: {e}"))?;

    ensure_ytm_mutation_ok(resp, "Failed to update album library state").await
}

pub async fn remove_from_playlist(
    client: &Client,
    playlist_id: &str,
    video_id: &str,
    set_video_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Sign in required to edit playlists")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    // Helper that calls browse/edit_playlist and verifies YouTube's JSON status == STATUS_SUCCEEDED
    async fn send_remove_action(
        client: &Client,
        sess: &AccountSession,
        lang: &str,
        clean_pid: &str,
        action: Value,
    ) -> Result<bool, String> {
        let body = json!({
            "context": web_remix_context(lang, None),
            "playlistId": clean_pid,
            "actions": [action]
        });

        let resp = apply_web_remix_headers(
            client.post("https://music.youtube.com/youtubei/v1/browse/edit_playlist?prettyPrint=false"),
            Some(sess),
            None,
        )
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("Failed to remove song from playlist: {e}"))?;

        if !resp.status().is_success() {
            return Err(format!("Failed to remove song from playlist (HTTP {})", resp.status()));
        }

        let data: Value = resp.json().await.unwrap_or(Value::Null);
        let status = data.get("status").and_then(|v| v.as_str()).unwrap_or("");
        Ok(status == "STATUS_SUCCEEDED")
    }

    // 1. Primary: ACTION_REMOVE_VIDEO with exact setVideoId + removedVideoId
    if !set_video_id.is_empty() {
        let primary_action = json!({
            "action": "ACTION_REMOVE_VIDEO",
            "removedVideoId": video_id,
            "setVideoId": set_video_id
        });
        if send_remove_action(client, sess, lang, clean_pid, primary_action).await? {
            return Ok(());
        }
    }

    // 2. Fallback: ACTION_REMOVE_VIDEO_BY_VIDEO_ID (handles stale/mismatched setVideoId)
    let fallback_action = json!({
        "action": "ACTION_REMOVE_VIDEO_BY_VIDEO_ID",
        "removedVideoId": video_id
    });
    if send_remove_action(client, sess, lang, clean_pid, fallback_action).await? {
        return Ok(());
    }

    Err("YouTube Music rejected removing this track from the playlist.".into())
}

pub async fn edit_playlist_metadata(
    client: &Client,
    playlist_id: &str,
    title: &str,
    description: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Sign in required to edit playlists")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    let body = json!({
        "context": web_remix_context_for(lang, None, true),
        "playlistId": clean_pid,
        "actions": [
            { "action": "ACTION_SET_PLAYLIST_NAME", "playlistName": title },
            { "action": "ACTION_SET_PLAYLIST_DESCRIPTION", "playlistDescription": description }
        ]
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse/edit_playlist?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to update playlist: {e}"))?;

    ensure_ytm_mutation_ok(resp, "Failed to update playlist").await
}

/// Uploads a custom playlist cover photo to YouTube Music and attaches it via `ACTION_SET_CUSTOM_THUMBNAIL`.
pub async fn set_playlist_thumbnail(
    client: &Client,
    playlist_id: &str,
    image_path: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Sign in required to change playlist cover")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    let path_owned = image_path.to_string();
    let bytes = tokio::task::spawn_blocking(move || -> Result<Vec<u8>, String> {
        let meta = std::fs::metadata(&path_owned)
            .map_err(|e| format!("Failed to read image file: {e}"))?;
        if meta.len() == 0 {
            return Err("Selected image file is empty".into());
        }
        if meta.len() > 10 * 1024 * 1024 {
            return Err("Image must be smaller than 10 MB".into());
        }
        let data = std::fs::read(&path_owned)
            .map_err(|e| format!("Failed to read image file: {e}"))?;
        if data.is_empty() {
            return Err("Selected image file is empty".into());
        }
        if data.len() > 10 * 1024 * 1024 {
            return Err("Image must be smaller than 10 MB".into());
        }
        Ok(data)
    })
    .await
    .map_err(|e| format!("Failed to read image file: {e}"))??;

    let lower = image_path.to_lowercase();
    let mime = if lower.ends_with(".png") {
        "image/png"
    } else if lower.ends_with(".webp") {
        "image/webp"
    } else {
        "image/jpeg"
    };

    // Step 1: Request a resumable Scotty upload URL from YouTube Music (explicit Content-Length: 0 for UploadServer)
    let start_resp = apply_web_remix_auth_headers(
        client.post("https://music.youtube.com/playlist_image_upload/playlist_custom_thumbnail"),
        Some(sess),
        None,
    )
    .header("X-Goog-Upload-Command", "start")
    .header("X-Goog-Upload-Protocol", "resumable")
    .header("X-Goog-Upload-Header-Content-Length", bytes.len().to_string())
    .header("X-Goog-Upload-Header-Content-Type", mime)
    .header(reqwest::header::CONTENT_LENGTH, "0")
    .body(Vec::<u8>::new())
    .send()
    .await
    .map_err(|e| format!("Failed to start cover upload: {e}"))?;

    if !start_resp.status().is_success() {
        return Err(format!("Failed to start cover upload (HTTP {})", start_resp.status()));
    }

    let upload_url = start_resp
        .headers()
        .get("x-goog-upload-url")
        .and_then(|v| v.to_str().ok())
        .map(|s| s.to_string())
        .or_else(|| {
            start_resp
                .headers()
                .get("x-guploader-uploadid")
                .and_then(|v| v.to_str().ok())
                .map(|id| {
                    format!(
                        "https://music.youtube.com/playlist_image_upload/playlist_custom_thumbnail?upload_id={id}&upload_protocol=resumable"
                    )
                })
        })
        .ok_or("YouTube Music did not return an upload URL")?;

    // Step 2: Upload the raw image bytes and finalize to obtain the encryptedBlobId
    let up_resp = apply_web_remix_auth_headers(client.post(&upload_url), Some(sess), None)
        .header("X-Goog-Upload-Command", "upload, finalize")
        .header("X-Goog-Upload-Offset", "0")
        .header("Content-Type", mime)
        .body(bytes)
        .send()
        .await
        .map_err(|e| format!("Failed to upload cover image: {e}"))?;

    if !up_resp.status().is_success() {
        return Err(format!("Failed to upload cover image (HTTP {})", up_resp.status()));
    }

    let up_text = up_resp.text().await.unwrap_or_default();
    let blob_id = if let Ok(v) = serde_json::from_str::<Value>(&up_text) {
        v.get("encryptedBlobId")
            .or_else(|| v.get("playlistScottyEncryptedBlobId"))
            .or_else(|| v.pointer("/blobStorageImageData/encryptedBlobId"))
            .and_then(|s| s.as_str())
            .map(|s| s.to_string())
    } else {
        let trimmed = up_text.trim().trim_matches('"');
        if !trimmed.is_empty() && !trimmed.starts_with('<') {
            Some(trimmed.to_string())
        } else {
            None
        }
    }
    .ok_or("YouTube Music did not return a thumbnail blob ID")?;

    // Step 3: Attach the uploaded thumbnail to the playlist via edit_playlist.
    // YouTube Music WEB_REMIX requires both `imageKey` and `playlistScottyEncryptedBlobId`.
    let body = json!({
        "context": web_remix_context(lang, None),
        "playlistId": clean_pid,
        "actions": [{
            "action": "ACTION_SET_CUSTOM_THUMBNAIL",
            "addedCustomThumbnail": {
                "imageKey": {
                    "type": "PLAYLIST_IMAGE_TYPE_CUSTOM_THUMBNAIL",
                    "name": "studio_square_thumbnail"
                },
                "playlistScottyEncryptedBlobId": blob_id
            }
        }]
    });

    let attach_resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse/edit_playlist?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to save playlist cover: {e}"))?;

    let status = attach_resp.status();
    let txt = attach_resp.text().await.unwrap_or_default();
    if !status.is_success() {
        return Err(format!("Failed to save playlist cover (HTTP {status})"));
    }
    if let Ok(v) = serde_json::from_str::<Value>(&txt) {
        if let Some(st) = v.get("status").and_then(|s| s.as_str()) {
            if st == "STATUS_SUCCEEDED" {
                return Ok(());
            }
            return Err(format!("YouTube Music rejected the playlist cover ({st})"));
        }
        if let Some(err_msg) = v.pointer("/error/message").and_then(|s| s.as_str()) {
            return Err(format!("Failed to save playlist cover: {err_msg}"));
        }
    }
    if txt.contains("STATUS_FAILED") {
        return Err("YouTube Music rejected the playlist cover".into());
    }
    Ok(())
}

/// Validates whether a local file path has a YouTube Music supported upload extension.
pub(crate) fn is_supported_upload_extension(ext: &str) -> bool {
    matches!(
        ext.to_ascii_lowercase().as_str(),
        "mp3" | "m4a" | "wma" | "flac" | "ogg"
    )
}

/// Uploads a local audio file (`.mp3`, `.m4a`, `.wma`, `.flac`, `.ogg`, up to 300 MB)
/// directly to the user's YouTube Music cloud library via Google's resumable Scotty upload endpoint.
pub async fn upload_song(
    client: &Client,
    file_path: &str,
    session: Option<&AccountSession>,
) -> Result<String, String> {
    let sess = session.ok_or("Sign in required to upload songs to YouTube Music")?;
    let path = std::path::Path::new(file_path);
    if !path.is_file() {
        return Err("Audio file not found".into());
    }
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("");
    if !is_supported_upload_extension(ext) {
        return Err("Unsupported format. YouTube Music accepts MP3, M4A, FLAC, OGG, and WMA.".into());
    }
    let file_name = path
        .file_name()
        .and_then(|n| n.to_str())
        .filter(|n| !n.trim().is_empty())
        .ok_or("Invalid audio file name")?
        .to_string();

    let meta = std::fs::metadata(path).map_err(|e| format!("Failed to read file metadata: {e}"))?;
    let file_size = meta.len();
    if file_size == 0 {
        return Err("Audio file is empty".into());
    }
    if file_size >= 314_572_800 {
        return Err("File exceeds YouTube Music's 300 MB upload limit".into());
    }

    // Step 1: Start resumable Scotty upload session on upload.youtube.com/upload/usermusic/http
    let start_body = format!("filename={file_name}");
    let start_resp = apply_web_remix_auth_headers(
        client.post("https://upload.youtube.com/upload/usermusic/http?authuser=0"),
        Some(sess),
        None,
    )
    .header("Content-Type", "application/x-www-form-urlencoded;charset=utf-8")
    .header("X-Goog-Upload-Command", "start")
    .header("X-Goog-Upload-Header-Content-Length", file_size.to_string())
    .header("X-Goog-Upload-Protocol", "resumable")
    .body(start_body)
    .send()
    .await
    .map_err(|e| format!("Failed to start song upload: {e}"))?;

    if !start_resp.status().is_success() {
        return Err(format!("Failed to start song upload (HTTP {})", start_resp.status()));
    }

    let upload_url = start_resp
        .headers()
        .get("x-goog-upload-url")
        .and_then(|v| v.to_str().ok())
        .map(|s| s.to_string())
        .ok_or("YouTube Music did not return an upload URL")?;

    // Step 2: Stream/read the audio bytes off the async runtime and upload + finalize
    let path_owned = path.to_path_buf();
    let bytes = tokio::task::spawn_blocking(move || std::fs::read(&path_owned))
        .await
        .map_err(|e| format!("Upload read task failed: {e}"))?
        .map_err(|e| format!("Failed to read audio file: {e}"))?;

    let up_resp = apply_web_remix_auth_headers(client.post(&upload_url), Some(sess), None)
        .header("Content-Type", "application/octet-stream")
        .header("X-Goog-Upload-Command", "upload, finalize")
        .header("X-Goog-Upload-Offset", "0")
        .body(bytes)
        .send()
        .await
        .map_err(|e| format!("Failed to upload audio data: {e}"))?;

    let status = up_resp.status();
    if status.is_success() {
        return Ok("STATUS_SUCCEEDED".into());
    }
    if status.as_u16() == 409 {
        return Ok("STATUS_DUPLICATE".into());
    }
    Err(format!("YouTube Music rejected the upload (HTTP {status})"))
}

pub async fn delete_playlist(
    client: &Client,
    playlist_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Sign in required to delete playlists")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    let body = json!({
        "context": web_remix_context_for(lang, None, true),
        "playlistId": clean_pid,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/playlist/delete?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to delete playlist: {e}"))?;

    ensure_ytm_mutation_ok(resp, "Failed to delete playlist").await
}

pub async fn browse_shelves(
    client: &Client,
    browse_id: &str,
    params: Option<&str>,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Shelf>, String> {
    let mut body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "browseId": browse_id,
    });
    if let Some(p) = params {
        if !p.is_empty() {
            body["params"] = Value::String(p.to_string());
        }
    }

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Network error: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music returned HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Failed to read response: {e}"))?;

    let mut shelves = Vec::new();
    let mut moods = Vec::new();
    extract_shelves_and_moods(&data, &mut shelves, &mut moods);
    Ok(shelves)
}

/// Fetches a full Artist page (`UC...`) including header info, top songs, and discography shelves.
/// If `browse_id` is empty, resolves the artist channel ID via YouTube Music artist search.
pub async fn get_artist(
    client: &Client,
    browse_id: &str,
    fallback_name: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<ArtistDetail, String> {
    let normalized = normalize_library_artist_browse_id(browse_id);
    let trimmed = normalized.as_str();
    let resolved_id = if !trimmed.is_empty()
        && (trimmed.starts_with("UC") || trimmed.starts_with("MPAD") || trimmed.starts_with("FEmusic"))
    {
        trimmed.to_string()
    } else {
        find_artist_browse_id(client, fallback_name, lang, session)
            .await
            .ok_or_else(|| format!("Artist \"{fallback_name}\" not found"))?
    };

    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "browseId": resolved_id,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to load artist: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music returned HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Failed to parse artist response: {e}"))?;

    let mut name = String::new();
    let mut description = String::new();
    let mut subscribers = String::new();
    let mut thumbnail_url = String::new();

    if let Some(h) = find_object_by_key(&data, "musicImmersiveHeaderRenderer")
        .or_else(|| find_object_by_key(&data, "musicVisualHeaderRenderer"))
    {
        if let Some(t) = runs_text(h.get("title")) {
            name = t;
        }
        if let Some(d) = runs_text(h.get("description")) {
            description = d;
        }
        let monthly = runs_text(h.get("monthlyListenerCount")).unwrap_or_default();
        let sub_count = runs_text(
            h.pointer("/subscriptionButton/subscribeButtonRenderer/subscriberCountText")
                .or_else(|| h.pointer("/subscriptionButton/subscribeButtonRenderer/longSubscriberCountText")),
        )
        .unwrap_or_default();
        subscribers = match (monthly.trim(), sub_count.trim()) {
            (m, s) if !m.is_empty() && !s.is_empty() => format!("{m} • {s}"),
            (m, _) if !m.is_empty() => m.to_string(),
            (_, s) if !s.is_empty() => s.to_string(),
            _ => String::new(),
        };
        // Preserve YouTube Music's full widescreen artist hero banner (never crush to 544x544 square!)
        let (banner_raw, hi_fallback) = extract_thumbnails(
            h.pointer("/thumbnail/musicThumbnailRenderer/thumbnail")
                .or_else(|| h.pointer("/foregroundThumbnail/musicThumbnailRenderer/thumbnail")),
        );
        thumbnail_url = if !banner_raw.is_empty() {
            upgrade_artist_banner_url(&banner_raw)
        } else {
            hi_fallback
        };
    }

    if name.is_empty() {
        name = fallback_name.trim().to_string();
    }

    // Top songs come from the primary `musicShelfRenderer` on artist pages
    let mut top_songs = Vec::new();
    let mut seen = HashSet::new();
    if let Some(song_shelf) = find_object_by_key(&data, "musicShelfRenderer") {
        collect_tracks_recursive(
            song_shelf,
            &mut top_songs,
            &mut seen,
            "",
            &thumbnail_url,
            &name,
            Some(&resolved_id),
            None,
        );
    }

    // Remaining discography carousels (Albums, Singles, Featured on, etc.)
    let mut shelves = Vec::new();
    let mut moods = Vec::new();
    extract_shelves_and_moods(&data, &mut shelves, &mut moods);
    // Avoid duplicating Top Songs shelf if extract_shelves_and_moods also picked up musicShelfRenderer
    if !top_songs.is_empty() {
        let top_ids: HashSet<&str> = top_songs.iter().map(|t| t.video_id.as_str()).collect();
        shelves.retain(|s| {
            let track_overlap = s
                .items
                .iter()
                .filter(|i| i.kind == "track" && top_ids.contains(i.video_id.as_str()))
                .count();
            !(track_overlap > 0 && track_overlap * 2 >= s.items.len())
        });
    }

    Ok(ArtistDetail {
        browse_id: resolved_id,
        name,
        description,
        subscribers,
        thumbnail_url,
        top_songs,
        shelves,
    })
}

async fn find_artist_browse_id(
    client: &Client,
    artist_name: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Option<String> {
    let query = artist_name
        .split([',', '&', '•'])
        .next()
        .unwrap_or(artist_name)
        .trim();
    if query.is_empty() {
        return None;
    }

    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "query": query,
        "params": "EgWKAQIgAWoKEAkQBRAKEAMQBA%3D%3D"
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/search?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .ok()?;

    if !resp.status().is_success() {
        return None;
    }
    let data: Value = resp.json().await.ok()?;
    let mut found = None;
    find_browse_id_by_page_type(&data, "MUSIC_PAGE_TYPE_ARTIST", "UC", &mut found);
    found
}

/// Resolves the Album `browseId` (`MPREb_...`) for a song when not already attached to Track metadata.
pub async fn resolve_album_browse_id(
    client: &Client,
    video_id: &str,
    title: &str,
    artist: &str,
    album_hint: Option<&str>,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<String, String> {
    // 1. Query `/next` for the exact videoId: YouTube Music embeds the album browseEndpoint on the active item!
    if !video_id.trim().is_empty() {
        let body = json!({
            "context": web_remix_context_for(lang, None, session.is_some()),
            "videoId": video_id,
            "isAudioOnly": true,
        });
        if let Ok(resp) = apply_web_remix_headers(
            client.post("https://music.youtube.com/youtubei/v1/next?prettyPrint=false"),
            session,
            None,
        )
        .json(&body)
        .send()
        .await
        {
            if resp.status().is_success() {
                if let Ok(data) = resp.json::<Value>().await {
                    if let Some(items) = data
                        .pointer("/contents/singleColumnMusicWatchNextResultsRenderer/tabbedRenderer/watchNextTabbedResultsRenderer/tabs/0/tabRenderer/content/musicQueueRenderer/content/playlistPanelRenderer/contents")
                        .and_then(|v| v.as_array())
                    {
                        for item in items {
                            if let Some(r) = item.get("playlistPanelVideoRenderer") {
                                if r.get("videoId").and_then(|v| v.as_str()) == Some(video_id) {
                                    let (_, alb_id) = extract_artist_and_album_browse_ids(r);
                                    if let Some(id) = alb_id {
                                        return Ok(id);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    // 2. Fallback: search YouTube Music Albums for "{album_hint or title} {artist}"
    let q = match album_hint.map(str::trim).filter(|s| !s.is_empty()) {
        Some(a) => format!("{a} {artist}"),
        None => format!("{title} {artist}"),
    };
    if let Ok(results) = search(client, q.trim(), SearchFilter::Albums, lang, session).await {
        if let Some(alb) = results.into_iter().find_map(|t| t.browse_id.filter(|b| b.starts_with("MPREb"))) {
            return Ok(alb);
        }
    }

    Err("Album not found for this track".into())
}

/// Builds a prioritized, ZERO-403 list of pure-Rust audio stream candidates respecting the user's audio quality setting.
/// Uses Apple VISIONOS adaptive MP4/AAC streams downloaded via fast HTTP 206 Range chunks (no WebView2, no PO token),
/// with automatic visitorData refresh on LOGIN_REQUIRED and clean ANDROID fallback.
pub async fn get_audio_candidates(
    client: &Client,
    video_id: &str,
    quality: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<AudioStreamCandidate>, String> {
    let mut vd = get_visitor_data(client).await;
    let mut candidates = Vec::new();
    let mut last_status: Option<(String, String)> = None;

    // 1 + 2. Run authenticated VISIONOS (Premium 256k) only when the account actually has Premium,
    //        or authenticated ANDROID_MUSIC immediately for `t_` private YouTube Music locker IDs;
    //        otherwise go straight to clean unauthenticated VISIONOS (avoids cookie-bound 403s!).
    let is_locker_upload = video_id.starts_with("t_");
    let try_auth_visionos =
        session.map(|s| s.is_premium).unwrap_or(false) && (quality == "max" || quality == "high");
    let (auth_vis_res, locker_res, unauth_vis_res) = tokio::join!(
        async {
            if try_auth_visionos {
                fetch_visionos_candidates(client, video_id, quality, &vd, session).await
            } else {
                Ok((Vec::new(), None))
            }
        },
        async {
            if is_locker_upload {
                if let Some(sess) = session {
                    return fetch_authenticated_music_candidates(client, video_id, quality, &vd, sess).await;
                }
            }
            Ok(Vec::new())
        },
        async {
            if is_locker_upload && session.is_some() {
                Ok((Vec::new(), None))
            } else {
                fetch_visionos_candidates(client, video_id, quality, &vd, None).await
            }
        },
    );

    if let Ok(locker_cands) = locker_res {
        candidates.extend(locker_cands);
    }

    if let Ok((auth_cands, status_info)) = auth_vis_res {
        candidates.extend(auth_cands);
        if last_status.is_none() {
            last_status = status_info;
        }
    }

    if let Ok((mut vis_cands, status_info)) = unauth_vis_res {
        if vis_cands.is_empty()
            && status_info
                .as_ref()
                .map(|(st, _)| st == "LOGIN_REQUIRED")
                .unwrap_or(false)
        {
            // Cached visitorData hit an anti-bot bucket -> refresh once and retry immediately.
            vd = refresh_visitor_data(client).await;
            if let Ok((retry_cands, retry_info)) =
                fetch_visionos_candidates(client, video_id, quality, &vd, None).await
            {
                vis_cands = retry_cands;
                if retry_info.is_some() {
                    last_status = retry_info;
                }
            }
        } else if status_info.is_some() {
            last_status = status_info;
        }
        candidates.extend(vis_cands);
    }

    // 3. Fallback: unauthenticated ANDROID + TVHTML5_SIMPLY_EMBEDDED_PLAYER (bypasses IP bot-checks!).
    if candidates.is_empty() && !(is_locker_upload && session.is_some()) {
        let (android_res, tv_res) = tokio::join!(
            fetch_android_candidates(client, video_id, quality, &vd),
            fetch_tv_embedded_candidates(client, video_id, quality, &vd, session),
        );
        if let Ok((tv_cands, status_info)) = tv_res {
            candidates.extend(tv_cands);
            if last_status.is_none() {
                last_status = status_info;
            }
        }
        if let Ok((android_cands, status_info)) = android_res {
            candidates.extend(android_cands);
            if last_status.is_none() {
                last_status = status_info;
            }
        }
    }

    // 4. Final fallback for signed-in accounts (private locker tracks OR bot-flagged IPs):
    //    try authenticated ANDROID_MUSIC, authenticated VISIONOS (www.youtube.com origin!),
    //    authenticated TV_EMBEDDED, and authenticated ANDROID_VR concurrently.
    if candidates.is_empty() {
        if let Some(sess) = session {
            let (ym_res, auth_vis_fb_res, vr_res, tv_auth_res) = tokio::join!(
                fetch_authenticated_music_candidates(client, video_id, quality, &vd, sess),
                async {
                    if try_auth_visionos {
                        Ok((Vec::new(), None))
                    } else {
                        fetch_visionos_candidates(client, video_id, quality, &vd, Some(sess)).await
                    }
                },
                fetch_authenticated_adaptive(client, video_id, quality, &vd, sess),
                fetch_tv_embedded_candidates(client, video_id, quality, &vd, Some(sess)),
            );
            if let Ok(ym_cands) = ym_res {
                candidates.extend(ym_cands);
            }
            if let Ok((vis_cands, _)) = auth_vis_fb_res {
                candidates.extend(vis_cands);
            }
            if let Ok(vr_cands) = vr_res {
                candidates.extend(vr_cands);
            }
            if let Ok((tv_cands, _)) = tv_auth_res {
                candidates.extend(tv_cands);
            }
        }
    }

    if candidates.is_empty() {
        if let Some((status, reason)) = last_status {
            if status != "OK" {
                return Err(format!("Unplayable track ({status}): {reason}"));
            }
        }
        return Err("No playable stream found for this track".into());
    }

    Ok(candidates)
}

/// Recovery resolver invoked if initial audio candidates fail during download (e.g. stale visitorData -> HTTP 403).
/// Forces a fresh anonymous visitorData and returns unauthenticated VISIONOS + ANDROID fallback candidates.
pub async fn get_audio_candidates_fresh(
    client: &Client,
    video_id: &str,
    quality: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<AudioStreamCandidate>, String> {
    let vd = refresh_visitor_data(client).await;
    let mut candidates = Vec::new();

    // Try fresh anonymous visitorData VISIONOS, empty-visitorData VISIONOS (bypasses flagged buckets),
    // TVHTML5_SIMPLY_EMBEDDED_PLAYER, and ANDROID concurrently for bulletproof 403 / bot-check recovery.
    let (vis_fresh_res, vis_novd_res, tv_res, and_res) = tokio::join!(
        fetch_visionos_candidates(client, video_id, quality, &vd, None),
        fetch_visionos_candidates(client, video_id, quality, "", None),
        fetch_tv_embedded_candidates(client, video_id, quality, &vd, session),
        fetch_android_candidates(client, video_id, quality, &vd),
    );
    if let Ok((vis_cands, _)) = vis_fresh_res {
        candidates.extend(vis_cands);
    }
    if let Ok((vis_cands, _)) = vis_novd_res {
        candidates.extend(vis_cands);
    }
    if let Ok((tv_cands, _)) = tv_res {
        candidates.extend(tv_cands);
    }
    if let Ok((and_cands, _)) = and_res {
        candidates.extend(and_cands);
    }
    if candidates.is_empty() {
        if let Some(sess) = session {
            let (ym_res, auth_vis_res, vr_res) = tokio::join!(
                fetch_authenticated_music_candidates(client, video_id, quality, &vd, sess),
                fetch_visionos_candidates(client, video_id, quality, &vd, Some(sess)),
                fetch_authenticated_adaptive(client, video_id, quality, &vd, sess),
            );
            if let Ok(ym_cands) = ym_res {
                candidates.extend(ym_cands);
            }
            if let Ok((vis_cands, _)) = auth_vis_res {
                candidates.extend(vis_cands);
            }
            if let Ok(vr_cands) = vr_res {
                candidates.extend(vr_cands);
            }
        }
    }
    if candidates.is_empty() {
        return Err("No playable stream found after refresh".into());
    }
    Ok(candidates)
}

async fn fetch_visionos_candidates(
    client: &Client,
    video_id: &str,
    quality: &str,
    vd: &str,
    session: Option<&AccountSession>,
) -> Result<(Vec<AudioStreamCandidate>, Option<(String, String)>), String> {
    let mut client_ctx = json!({
        "clientName": "VISIONOS",
        "clientVersion": VISIONOS_CLIENT_VERSION,
        "deviceMake": "Apple",
        "deviceModel": "RealityDevice17,1",
        "osName": "visionOS",
        "osVersion": "26.5.23O471",
        "hl": "en",
        "gl": "US"
    });
    if !vd.is_empty() {
        client_ctx["visitorData"] = Value::String(vd.to_string());
    }
    let body = json!({
        "videoId": video_id,
        "context": {
            "client": client_ctx
        },
        "contentCheckOk": true,
        "racyCheckOk": true
    });

    let mut req = client
        .post("https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", VISIONOS_USER_AGENT);
    if !vd.is_empty() {
        req = req.header("X-Goog-Visitor-Id", vd);
    }
    if let Some(sess) = session {
        req = req
            .header("Cookie", &sess.cookie)
            .header(
                "Authorization",
                compute_authorization_header_for_origin(&sess.cookie, &sess.sapisid, YT_WWW_ORIGIN),
            )
            .header("Origin", YT_WWW_ORIGIN)
            .header("X-Origin", YT_WWW_ORIGIN)
            .header("X-Goog-AuthUser", "0");
    }

    let resp = req
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("Failed to request audio stream: {e}"))?;

    if !resp.status().is_success() {
        let code = resp.status();
        return Ok((Vec::new(), Some((format!("HTTP_{}", code.as_u16()), code.to_string()))));
    }

    let data: Value = resp.json().await.map_err(|e| e.to_string())?;
    let status = data
        .pointer("/playabilityStatus/status")
        .and_then(|v| v.as_str())
        .unwrap_or("UNKNOWN")
        .to_string();
    if status != "OK" {
        let reason = data
            .pointer("/playabilityStatus/reason")
            .and_then(|v| v.as_str())
            .unwrap_or("Track unavailable")
            .to_string();
        return Ok((Vec::new(), Some((status, reason))));
    }

    let duration_secs = data
        .pointer("/videoDetails/lengthSeconds")
        .and_then(|v| v.as_str())
        .and_then(|s| s.parse::<f64>().ok())
        .unwrap_or(0.0);

    let mut found: Vec<(u64, AudioStreamCandidate)> = Vec::new();
    if let Some(adapt) = data
        .pointer("/streamingData/adaptiveFormats")
        .and_then(|v| v.as_array())
    {
        for fmt in adapt {
            let mime = fmt.get("mimeType").and_then(|v| v.as_str()).unwrap_or("");
            // Require AAC-in-MP4 (`mp4a`): skip EC-3/AC-3 Dolby streams which Symphonia cannot decode
            if !mime.starts_with("audio/mp4") || !mime.contains("mp4a") {
                continue;
            }
            let Some(url) = fmt.get("url").and_then(|v| v.as_str()) else {
                continue;
            };
            // Skip non-default AI-dubbed tracks when audioTrack.audioIsDefault == false
            let is_non_default_dub = fmt
                .pointer("/audioTrack/audioIsDefault")
                .and_then(|v| v.as_bool())
                == Some(false);
            let bitrate = fmt.get("bitrate").and_then(|v| v.as_u64()).unwrap_or(0);
            let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
            let len = fmt
                .get("contentLength")
                .and_then(|v| v.as_str())
                .and_then(|s| s.parse::<u64>().ok());

            // Quality preference score: higher score tried first (default/original audio track strongly prioritized)
            let base_priority: u64 = match quality {
                "low" => match itag {
                    139 => 1_000_000,
                    140 => 500_000,
                    _ => bitrate.min(400_000),
                },
                "high" => {
                    if bitrate > 175_000 {
                        200_000 + bitrate
                    } else {
                        1_000_000 + bitrate
                    }
                }
                _ => {
                    // "max": prefer 256 kbps (itag 141) -> 128 kbps (itag 140) -> 48 kbps (itag 139)
                    1_000_000 + bitrate
                }
            };
            let priority = if is_non_default_dub {
                base_priority / 10
            } else {
                base_priority + 10_000_000
            };

            found.push((
                priority,
                AudioStreamCandidate {
                    url: url.to_string(),
                    user_agent: VISIONOS_USER_AGENT.to_string(),
                    cookie: session.map(|s| s.cookie.clone()),
                    origin: session.map(|_| YT_WWW_ORIGIN.to_string()),
                    bitrate_kbps: (bitrate / 1000).max(48) as u32,
                    itag,
                    duration_secs,
                    content_length: len,
                    prefer_chunked: true,
                },
            ));
        }
    }

    found.sort_by(|a, b| b.0.cmp(&a.0));
    let out: Vec<AudioStreamCandidate> = found.into_iter().take(3).map(|(_, c)| c).collect();
    Ok((out, Some(("OK".into(), String::new()))))
}

async fn fetch_android_candidates(
    client: &Client,
    video_id: &str,
    quality: &str,
    vd: &str,
) -> Result<(Vec<AudioStreamCandidate>, Option<(String, String)>), String> {
    let mut client_ctx = json!({
        "clientName": "ANDROID",
        "clientVersion": ANDROID_CLIENT_VERSION,
        "androidSdkVersion": 34,
        "osName": "Android",
        "osVersion": "14",
        "hl": "en",
        "gl": "US"
    });
    if !vd.is_empty() {
        client_ctx["visitorData"] = Value::String(vd.to_string());
    }
    let body = json!({
        "videoId": video_id,
        "context": {
            "client": client_ctx
        },
        "contentCheckOk": true,
        "racyCheckOk": true
    });

    let mut req = client
        .post("https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", ANDROID_USER_AGENT);
    if !vd.is_empty() {
        req = req.header("X-Goog-Visitor-Id", vd);
    }

    let resp = req
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("Failed to request audio stream: {e}"))?;

    if !resp.status().is_success() {
        let code = resp.status();
        return Ok((Vec::new(), Some((format!("HTTP_{}", code.as_u16()), code.to_string()))));
    }

    let data: Value = resp.json().await.map_err(|e| e.to_string())?;
    let status = data
        .pointer("/playabilityStatus/status")
        .and_then(|v| v.as_str())
        .unwrap_or("UNKNOWN")
        .to_string();
    if status != "OK" {
        let reason = data
            .pointer("/playabilityStatus/reason")
            .and_then(|v| v.as_str())
            .unwrap_or("Track unavailable")
            .to_string();
        return Ok((Vec::new(), Some((status, reason))));
    }

    let duration_secs = data
        .pointer("/videoDetails/lengthSeconds")
        .and_then(|v| v.as_str())
        .and_then(|s| s.parse::<f64>().ok())
        .unwrap_or(0.0);

    let mut candidates = Vec::new();
    if let Some(adapt) = data
        .pointer("/streamingData/adaptiveFormats")
        .and_then(|v| v.as_array())
    {
        let target_itags: &[u32] = if quality == "low" { &[139, 140] } else { &[140, 139] };
        for &target in target_itags {
            for default_only in [true, false] {
                for fmt in adapt {
                    let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
                    if itag != target {
                        continue;
                    }
                    let is_non_default_dub = fmt
                        .pointer("/audioTrack/audioIsDefault")
                        .and_then(|v| v.as_bool())
                        == Some(false);
                    if default_only && is_non_default_dub {
                        continue;
                    }
                    if !default_only && !is_non_default_dub {
                        continue;
                    }
                    if let Some(url) = fmt.get("url").and_then(|v| v.as_str()) {
                        let len = fmt
                            .get("contentLength")
                            .and_then(|v| v.as_str())
                            .and_then(|s| s.parse::<u64>().ok());
                        let bitrate = fmt.get("bitrate").and_then(|v| v.as_u64()).unwrap_or(128_000);
                        candidates.push(AudioStreamCandidate {
                            url: url.to_string(),
                            user_agent: ANDROID_USER_AGENT.to_string(),
                            cookie: None,
                            origin: None,
                            bitrate_kbps: (bitrate / 1000).max(48) as u32,
                            itag,
                            duration_secs,
                            content_length: len,
                            prefer_chunked: true,
                        });
                    }
                }
            }
        }
    }

    if let Some(formats) = data
        .pointer("/streamingData/formats")
        .and_then(|v| v.as_array())
    {
        for fmt in formats {
            let mime = fmt.get("mimeType").and_then(|v| v.as_str()).unwrap_or("");
            if !mime.contains("mp4") {
                continue;
            }
            if let Some(url) = fmt.get("url").and_then(|v| v.as_str()) {
                let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(18) as u32;
                candidates.push(AudioStreamCandidate {
                    url: url.to_string(),
                    user_agent: ANDROID_USER_AGENT.to_string(),
                    cookie: None,
                    origin: None,
                    bitrate_kbps: 128,
                    itag,
                    duration_secs,
                    content_length: None,
                    prefer_chunked: false,
                });
            }
        }
    }

    Ok((candidates, Some(("OK".into(), String::new()))))
}

async fn fetch_authenticated_adaptive(
    client: &Client,
    video_id: &str,
    quality: &str,
    vd: &str,
    sess: &AccountSession,
) -> Result<Vec<AudioStreamCandidate>, String> {
    // Try ANDROID_VR with user's Google session to obtain Premium 256kbps (itag 141) / 128kbps (itag 140)
    let mut client_ctx = json!({
        "clientName": "ANDROID_VR",
        "clientVersion": ANDROID_VR_CLIENT_VERSION,
        "deviceMake": "Oculus",
        "deviceModel": "Quest 3",
        "androidSdkVersion": 32,
        "osName": "Android",
        "osVersion": "12L",
        "hl": "en",
        "gl": "US"
    });
    if !vd.is_empty() {
        client_ctx["visitorData"] = Value::String(vd.to_string());
    }
    let body = json!({
        "videoId": video_id,
        "context": {
            "client": client_ctx
        },
        "contentCheckOk": true,
        "racyCheckOk": true
    });

    let mut req = client
        .post("https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", ANDROID_VR_USER_AGENT)
        .header("Cookie", &sess.cookie)
        .header(
            "Authorization",
            compute_authorization_header_for_origin(&sess.cookie, &sess.sapisid, YT_WWW_ORIGIN),
        )
        .header("Origin", YT_WWW_ORIGIN)
        .header("X-Origin", YT_WWW_ORIGIN)
        .header("X-Goog-AuthUser", "0");
    if !vd.is_empty() {
        req = req.header("X-Goog-Visitor-Id", vd);
    }

    let resp = req
        .json(&body)
        .send()
        .await
        .map_err(|e| e.to_string())?;

    if !resp.status().is_success() {
        return Ok(Vec::new());
    }
    let data: Value = resp.json().await.map_err(|e| e.to_string())?;
    if data.pointer("/playabilityStatus/status").and_then(|v| v.as_str()) != Some("OK") {
        return Ok(Vec::new());
    }

    let duration_secs = data
        .pointer("/videoDetails/lengthSeconds")
        .and_then(|v| v.as_str())
        .and_then(|s| s.parse::<f64>().ok())
        .unwrap_or(0.0);

    let mut found: Vec<(u64, AudioStreamCandidate)> = Vec::new();
    if let Some(adapt) = data
        .pointer("/streamingData/adaptiveFormats")
        .and_then(|v| v.as_array())
    {
        for fmt in adapt {
            let mime = fmt.get("mimeType").and_then(|v| v.as_str()).unwrap_or("");
            if !mime.starts_with("audio/mp4") || !mime.contains("mp4a") {
                continue;
            }
            let Some(url) = fmt.get("url").and_then(|v| v.as_str()) else {
                continue;
            };
            let is_non_default_dub = fmt
                .pointer("/audioTrack/audioIsDefault")
                .and_then(|v| v.as_bool())
                == Some(false);
            let bitrate = fmt.get("bitrate").and_then(|v| v.as_u64()).unwrap_or(0);
            let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
            let len = fmt
                .get("contentLength")
                .and_then(|v| v.as_str())
                .and_then(|s| s.parse::<u64>().ok());

            let base_priority: u64 = match quality {
                "low" => match itag {
                    139 => 1_000_000,
                    140 => 500_000,
                    _ => bitrate.min(400_000),
                },
                "high" => {
                    if bitrate > 165_000 {
                        200_000 + bitrate
                    } else {
                        1_000_000 + bitrate
                    }
                }
                _ => 1_000_000 + bitrate,
            };
            let priority = if is_non_default_dub {
                base_priority / 10
            } else {
                base_priority + 10_000_000
            };

            found.push((
                priority,
                AudioStreamCandidate {
                    url: url.to_string(),
                    user_agent: ANDROID_VR_USER_AGENT.to_string(),
                    cookie: Some(sess.cookie.clone()),
                    origin: Some(YT_WWW_ORIGIN.into()),
                    bitrate_kbps: (bitrate / 1000).max(48) as u32,
                    itag,
                    duration_secs,
                    content_length: len,
                    prefer_chunked: true,
                },
            ));
        }
    }

    found.sort_by(|a, b| b.0.cmp(&a.0));
    Ok(found.into_iter().take(2).map(|(_, c)| c).collect())
}

/// Authenticated `ANDROID_MUSIC` player request against `music.youtube.com/youtubei/v1/player`.
/// Purpose-built for privately uploaded songs in the user's YouTube Music locker (both Free & Premium accounts).
async fn fetch_authenticated_music_candidates(
    client: &Client,
    video_id: &str,
    quality: &str,
    vd: &str,
    sess: &AccountSession,
) -> Result<Vec<AudioStreamCandidate>, String> {
    let mut client_ctx = json!({
        "clientName": "ANDROID_MUSIC",
        "clientVersion": ANDROID_MUSIC_CLIENT_VERSION,
        "androidSdkVersion": 34,
        "osName": "Android",
        "osVersion": "14",
        "hl": "en",
        "gl": "US"
    });
    if !vd.is_empty() {
        client_ctx["visitorData"] = Value::String(vd.to_string());
    }
    let body = json!({
        "videoId": video_id,
        "context": {
            "client": client_ctx
        },
        "contentCheckOk": true,
        "racyCheckOk": true
    });

    let mut req = client
        .post("https://music.youtube.com/youtubei/v1/player?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", ANDROID_MUSIC_USER_AGENT)
        .header("Cookie", &sess.cookie)
        .header("Authorization", compute_authorization_header(&sess.cookie, &sess.sapisid))
        .header("Origin", "https://music.youtube.com")
        .header("X-Origin", "https://music.youtube.com")
        .header("X-Goog-AuthUser", "0");
    if !vd.is_empty() {
        req = req.header("X-Goog-Visitor-Id", vd);
    }

    let resp = req
        .json(&body)
        .send()
        .await
        .map_err(|e| e.to_string())?;

    if !resp.status().is_success() {
        return Ok(Vec::new());
    }
    let data: Value = resp.json().await.map_err(|e| e.to_string())?;
    if data.pointer("/playabilityStatus/status").and_then(|v| v.as_str()) != Some("OK") {
        return Ok(Vec::new());
    }

    let duration_secs = data
        .pointer("/videoDetails/lengthSeconds")
        .and_then(|v| v.as_str())
        .and_then(|s| s.parse::<f64>().ok())
        .unwrap_or(0.0);

    let mut found: Vec<(u64, AudioStreamCandidate)> = Vec::new();
    if let Some(adapt) = data
        .pointer("/streamingData/adaptiveFormats")
        .and_then(|v| v.as_array())
    {
        for fmt in adapt {
            let mime = fmt.get("mimeType").and_then(|v| v.as_str()).unwrap_or("");
            if !mime.starts_with("audio/mp4") || !mime.contains("mp4a") {
                continue;
            }
            let Some(url) = fmt.get("url").and_then(|v| v.as_str()) else {
                continue;
            };
            let bitrate = fmt.get("bitrate").and_then(|v| v.as_u64()).unwrap_or(0);
            let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
            let len = fmt
                .get("contentLength")
                .and_then(|v| v.as_str())
                .and_then(|s| s.parse::<u64>().ok());

            let priority: u64 = match quality {
                "low" => match itag {
                    139 => 1_000_000,
                    140 => 500_000,
                    _ => bitrate.min(400_000),
                },
                "high" => {
                    if bitrate > 165_000 {
                        200_000 + bitrate
                    } else {
                        1_000_000 + bitrate
                    }
                }
                _ => 1_000_000 + bitrate,
            };

            found.push((
                priority,
                AudioStreamCandidate {
                    url: url.to_string(),
                    user_agent: ANDROID_MUSIC_USER_AGENT.to_string(),
                    cookie: Some(sess.cookie.clone()),
                    origin: Some("https://music.youtube.com".into()),
                    bitrate_kbps: (bitrate / 1000).max(48) as u32,
                    itag,
                    duration_secs,
                    content_length: len,
                    prefer_chunked: true,
                },
            ));
        }
    }

    // Fallback to progressive MP4/AAC formats if adaptiveFormats had no direct MP4 audio URL
    if found.is_empty() {
        if let Some(fmts) = data
            .pointer("/streamingData/formats")
            .and_then(|v| v.as_array())
        {
            for fmt in fmts {
                let mime = fmt.get("mimeType").and_then(|v| v.as_str()).unwrap_or("");
                if !mime.contains("mp4") || !mime.contains("mp4a") {
                    continue;
                }
                let Some(url) = fmt.get("url").and_then(|v| v.as_str()) else {
                    continue;
                };
                let bitrate = fmt.get("bitrate").and_then(|v| v.as_u64()).unwrap_or(96_000);
                let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(18) as u32;
                let len = fmt
                    .get("contentLength")
                    .and_then(|v| v.as_str())
                    .and_then(|s| s.parse::<u64>().ok());
                found.push((
                    bitrate,
                    AudioStreamCandidate {
                        url: url.to_string(),
                        user_agent: ANDROID_MUSIC_USER_AGENT.to_string(),
                        cookie: Some(sess.cookie.clone()),
                        origin: Some("https://music.youtube.com".into()),
                        bitrate_kbps: (bitrate / 1000).max(48) as u32,
                        itag,
                        duration_secs,
                        content_length: len,
                        prefer_chunked: false,
                    },
                ));
            }
        }
    }

    found.sort_by(|a, b| b.0.cmp(&a.0));
    Ok(found.into_iter().take(2).map(|(_, c)| c).collect())
}

/// `TVHTML5_SIMPLY_EMBEDDED_PLAYER` resolver (works both anonymously and with signed-in `www.youtube.com` SAPISIDHASH).
/// Resists IP-level bot-checks that block VISIONOS/ANDROID on VPNs and flagged residential ISPs.
async fn fetch_tv_embedded_candidates(
    client: &Client,
    video_id: &str,
    quality: &str,
    vd: &str,
    session: Option<&AccountSession>,
) -> Result<(Vec<AudioStreamCandidate>, Option<(String, String)>), String> {
    let mut client_ctx = json!({
        "clientName": "TVHTML5_SIMPLY_EMBEDDED_PLAYER",
        "clientVersion": "2.0",
        "hl": "en",
        "gl": "US"
    });
    if !vd.is_empty() {
        client_ctx["visitorData"] = Value::String(vd.to_string());
    }
    let body = json!({
        "videoId": video_id,
        "context": {
            "client": client_ctx,
            "thirdParty": {
                "embedUrl": "https://music.youtube.com/"
            }
        },
        "contentCheckOk": true,
        "racyCheckOk": true
    });

    let mut req = client
        .post("https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", TV_EMBEDDED_USER_AGENT);
    if !vd.is_empty() {
        req = req.header("X-Goog-Visitor-Id", vd);
    }
    if let Some(sess) = session {
        req = req
            .header("Cookie", &sess.cookie)
            .header(
                "Authorization",
                compute_authorization_header_for_origin(&sess.cookie, &sess.sapisid, YT_WWW_ORIGIN),
            )
            .header("Origin", YT_WWW_ORIGIN)
            .header("X-Origin", YT_WWW_ORIGIN)
            .header("X-Goog-AuthUser", "0");
    }

    let resp = req
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("TV embedded request failed: {e}"))?;
    if !resp.status().is_success() {
        let code = resp.status();
        return Ok((Vec::new(), Some((format!("HTTP_{}", code.as_u16()), code.to_string()))));
    }

    let data: Value = resp.json().await.map_err(|e| e.to_string())?;
    let status = data
        .pointer("/playabilityStatus/status")
        .and_then(|v| v.as_str())
        .unwrap_or("UNKNOWN")
        .to_string();
    if status != "OK" {
        let reason = data
            .pointer("/playabilityStatus/reason")
            .and_then(|v| v.as_str())
            .unwrap_or("Track unavailable")
            .to_string();
        return Ok((Vec::new(), Some((status, reason))));
    }

    let duration_secs = data
        .pointer("/videoDetails/lengthSeconds")
        .and_then(|v| v.as_str())
        .and_then(|s| s.parse::<f64>().ok())
        .unwrap_or(0.0);

    let mut found: Vec<(u64, AudioStreamCandidate)> = Vec::new();
    if let Some(adapt) = data
        .pointer("/streamingData/adaptiveFormats")
        .and_then(|v| v.as_array())
    {
        for fmt in adapt {
            let mime = fmt.get("mimeType").and_then(|v| v.as_str()).unwrap_or("");
            if !mime.starts_with("audio/mp4") || !mime.contains("mp4a") {
                continue;
            }
            let Some(url) = fmt.get("url").and_then(|v| v.as_str()) else {
                continue;
            };
            let bitrate = fmt.get("bitrate").and_then(|v| v.as_u64()).unwrap_or(0);
            let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
            let len = fmt
                .get("contentLength")
                .and_then(|v| v.as_str())
                .and_then(|s| s.parse::<u64>().ok());
            let priority: u64 = match quality {
                "low" => match itag {
                    139 => 1_000_000,
                    140 => 500_000,
                    _ => bitrate.min(400_000),
                },
                "high" => {
                    if bitrate > 165_000 { 200_000 + bitrate } else { 1_000_000 + bitrate }
                }
                _ => 1_000_000 + bitrate,
            };
            found.push((
                priority,
                AudioStreamCandidate {
                    url: url.to_string(),
                    user_agent: TV_EMBEDDED_USER_AGENT.to_string(),
                    cookie: session.map(|s| s.cookie.clone()),
                    origin: Some(YT_WWW_ORIGIN.to_string()),
                    bitrate_kbps: (bitrate / 1000).max(48) as u32,
                    itag,
                    duration_secs,
                    content_length: len,
                    prefer_chunked: true,
                },
            ));
        }
    }

    found.sort_by(|a, b| b.0.cmp(&a.0));
    Ok((
        found.into_iter().take(2).map(|(_, c)| c).collect(),
        Some(("OK".into(), String::new())),
    ))
}

pub async fn get_up_next(
    client: &Client,
    video_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Track>, String> {
    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "videoId": video_id,
        "playlistId": format!("RDAMVM{video_id}"),
        "isAudioOnly": true,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/next?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to load queue: {e}"))?;

    if !resp.status().is_success() {
        return Ok(Vec::new());
    }

    let data: Value = resp.json().await.unwrap_or(Value::Null);
    let mut tracks = Vec::new();
    let mut seen = HashSet::new();
    seen.insert(video_id.to_string());

    let contents = data
        .pointer("/contents/singleColumnMusicWatchNextResultsRenderer/tabbedRenderer/watchNextTabbedResultsRenderer/tabs/0/tabRenderer/content/musicQueueRenderer/content/playlistPanelRenderer/contents")
        .and_then(|v| v.as_array());

    if let Some(items) = contents {
        for item in items {
            let Some(r) = item.get("playlistPanelVideoRenderer") else {
                continue;
            };
            let Some(vid) = r.get("videoId").and_then(|v| v.as_str()) else {
                continue;
            };
            if !seen.insert(vid.to_string()) {
                continue;
            }
            let title = runs_text(r.get("title")).unwrap_or_default();
            let long_parts = runs_parts(r.get("longBylineText"));
            let (parsed_artist, parsed_album, _) = split_metadata_parts(&long_parts);
            let artist = runs_text(r.get("shortBylineText"))
                .filter(|s| !s.is_empty())
                .unwrap_or(parsed_artist);
            let duration_text = runs_text(r.get("lengthText")).unwrap_or_default();
            let duration_secs = parse_duration_text(&duration_text);
            let (thumb, hi_thumb) = extract_thumbnails(r.get("thumbnail"));
            let (artist_browse_id, album_browse_id) = extract_artist_and_album_browse_ids(r);
            let artists = extract_artists_from_item(r);
            if !title.is_empty() {
                tracks.push(Track {
                    video_id: vid.to_string(),
                    set_video_id: None,
                    browse_id: None,
                    item_kind: None,
                    artist_browse_id: artist_browse_id.or_else(|| artists.first().and_then(|a| a.browse_id.clone())),
                    album_browse_id,
                    artists,
                    title,
                    artist,
                    album: parsed_album,
                    duration_secs,
                    duration_text,
                    thumbnail_url: thumb,
                    high_res_thumbnail_url: hi_thumb,
                    is_explicit: false,
                });
            }
        }
    }

    Ok(tracks)
}

pub async fn get_ytm_lyrics_fallback(
    client: &Client,
    video_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> LyricsState {
    let body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "videoId": video_id,
    });

    let Ok(resp) = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/next?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    else {
        return LyricsState::NotFound;
    };

    let Ok(data) = resp.json::<Value>().await else {
        return LyricsState::NotFound;
    };

    let tabs = data
        .pointer("/contents/singleColumnMusicWatchNextResultsRenderer/tabbedRenderer/watchNextTabbedResultsRenderer/tabs")
        .and_then(|v| v.as_array());

    let mut browse_id = None;
    if let Some(tabs) = tabs {
        for tab in tabs {
            if let Some(id) = tab
                .pointer("/tabRenderer/endpoint/browseEndpoint/browseId")
                .and_then(|v| v.as_str())
            {
                if id.starts_with("MPLYt") {
                    browse_id = Some(id.to_string());
                    break;
                }
            }
        }
    }

    let Some(bid) = browse_id else {
        return LyricsState::NotFound;
    };

    let browse_body = json!({
        "context": web_remix_context_for(lang, None, session.is_some()),
        "browseId": bid,
    });
    let Ok(bresp) = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&browse_body)
    .send()
    .await
    else {
        return LyricsState::NotFound;
    };

    let Ok(bdata) = bresp.json::<Value>().await else {
        return LyricsState::NotFound;
    };

    if let Some(text) = runs_text(
        bdata.pointer("/contents/sectionListRenderer/contents/0/musicDescriptionShelfRenderer/description"),
    ) {
        let lines: Vec<String> = text
            .lines()
            .map(|l| l.trim().to_string())
            .filter(|l| !l.is_empty())
            .collect();
        if !lines.is_empty() {
            return LyricsState::Plain(lines);
        }
    }

    LyricsState::NotFound
}

pub async fn verify_account(
    client: &Client,
    cookie: String,
    sapisid: String,
) -> Result<AccountSession, String> {
    let temp = AccountSession {
        cookie: cookie.clone(),
        sapisid: sapisid.clone(),
        account_name: String::new(),
        account_handle: String::new(),
        avatar_url: None,
        is_premium: false,
    };

    let body = json!({
        "context": web_remix_context("en", None),
        "deviceTheme": "DEVICE_THEME_SUPPORTED",
        "userInterfaceTheme": "USER_INTERFACE_THEME_DARK"
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/account/account_menu?prettyPrint=false"),
        Some(&temp),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Failed to load account: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("Could not verify session (HTTP {})", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Invalid account verification response: {e}"))?;

    let header = data
        .pointer("/actions/0/openPopupAction/popup/multiPageMenuRenderer/header/activeAccountHeaderRenderer")
        .ok_or("No active Google / YouTube Music account detected.")?;

    let account_name = runs_text(header.get("accountName")).unwrap_or_else(|| "User".into());
    let account_handle = runs_text(header.get("channelHandle"))
        .or_else(|| runs_text(header.get("email")))
        .unwrap_or_default();
    let avatar_url = header
        .pointer("/accountPhoto/thumbnails")
        .and_then(|v| v.as_array())
        .and_then(|arr| arr.last())
        .and_then(|t| t.get("url"))
        .and_then(|v| v.as_str())
        .map(|s| s.to_string());

    // Language-independent Premium detection: check AST for upgrade CTA endpoints/URLs
    // (SPunlimited, /music_premium, /premium) across all 20 languages with zero full-JSON allocation.
    let shows_upgrade_cta = has_premium_upgrade_cta(&data);
    let is_premium = !shows_upgrade_cta;

    Ok(AccountSession {
        cookie,
        sapisid,
        account_name,
        account_handle,
        avatar_url,
        is_premium,
    })
}

fn has_premium_upgrade_cta(val: &Value) -> bool {
    match val {
        Value::Object(map) => {
            if let Some(bid) = map.get("browseId").and_then(|v| v.as_str()) {
                if bid == "SPunlimited" || bid == "FEmusic_premium" {
                    return true;
                }
            }
            if let Some(url) = map.get("url").and_then(|v| v.as_str()) {
                let lower = url.to_ascii_lowercase();
                if lower.contains("/music_premium")
                    || lower.contains("youtube.com/premium")
                    || lower.contains("red_subscribe")
                {
                    return true;
                }
            }
            if let Some(text) = map.get("text").and_then(|v| v.as_str()) {
                let lower = text.to_lowercase();
                if lower.contains("get music premium")
                    || lower.contains("try music premium")
                    || lower.contains("obtener music premium")
                    || lower.contains("assinar o music premium")
                {
                    return true;
                }
            }
            map.values().any(has_premium_upgrade_cta)
        }
        Value::Array(arr) => arr.iter().any(has_premium_upgrade_cta),
        _ => false,
    }
}

// ==================== RECURSIVE PARSERS ====================

fn find_object_by_key<'a>(val: &'a Value, target_key: &str) -> Option<&'a Value> {
    match val {
        Value::Object(map) => {
            if let Some(found) = map.get(target_key) {
                return Some(found);
            }
            for v in map.values() {
                if let Some(found) = find_object_by_key(v, target_key) {
                    return Some(found);
                }
            }
            None
        }
        Value::Array(arr) => {
            for v in arr {
                if let Some(found) = find_object_by_key(v, target_key) {
                    return Some(found);
                }
            }
            None
        }
        _ => None,
    }
}

fn find_continuation(val: &Value) -> Option<String> {
    match val {
        Value::Object(map) => {
            if let Some(c) = map
                .get("nextContinuationData")
                .and_then(|v| v.get("continuation"))
                .and_then(|v| v.as_str())
            {
                return Some(c.to_string());
            }
            if let Some(c) = map
                .get("continuationCommand")
                .and_then(|v| v.get("token"))
                .and_then(|v| v.as_str())
            {
                return Some(c.to_string());
            }
            for v in map.values() {
                if let Some(found) = find_continuation(v) {
                    return Some(found);
                }
            }
            None
        }
        Value::Array(arr) => {
            for v in arr {
                if let Some(found) = find_continuation(v) {
                    return Some(found);
                }
            }
            None
        }
        _ => None,
    }
}

fn extract_shelves_and_moods(val: &Value, shelves: &mut Vec<Shelf>, moods: &mut Vec<MoodChip>) {
    let mut seen_moods = HashSet::new();
    for m in moods.iter() {
        seen_moods.insert(m.title.clone());
    }
    walk_browse(val, shelves, moods, &mut seen_moods);
}

fn walk_browse(
    val: &Value,
    shelves: &mut Vec<Shelf>,
    moods: &mut Vec<MoodChip>,
    seen_moods: &mut HashSet<String>,
) {
    match val {
        Value::Object(map) => {
            if let Some(carousel) = map.get("musicCarouselShelfRenderer") {
                let title = runs_text(
                    carousel.pointer("/header/musicCarouselShelfBasicHeaderRenderer/title"),
                )
                .unwrap_or_else(|| "Recommended".into());

                let mut items = Vec::new();
                let mut seen = HashSet::new();
                if let Some(contents) = carousel.get("contents").and_then(|v| v.as_array()) {
                    for item in contents {
                        if let Some(r) = item.get("musicResponsiveListItemRenderer") {
                            if let Some(t) = parse_responsive_item(r) {
                                if seen.insert(t.video_id.clone()) {
                                    items.push(MediaItem::from_track(t));
                                }
                            }
                        } else if let Some(r) = item.get("musicTwoRowItemRenderer") {
                            if let Some(mi) = parse_two_row_media_item(r) {
                                let key = if !mi.video_id.is_empty() {
                                    mi.video_id.clone()
                                } else {
                                    mi.browse_id.clone()
                                };
                                if !key.is_empty() && seen.insert(key) {
                                    items.push(mi);
                                }
                            }
                        } else if let Some(nav) = item.get("musicNavigationButtonRenderer") {
                            if let Some(m) = parse_mood_button(nav) {
                                if seen_moods.insert(m.title.clone()) {
                                    moods.push(m);
                                }
                            }
                        }
                    }
                }
                if !items.is_empty() {
                    shelves.push(Shelf { title, items });
                }
                return;
            }

            if let Some(shelf) = map.get("musicShelfRenderer") {
                let title = runs_text(shelf.get("title")).unwrap_or_else(|| "Songs".into());
                let mut items = Vec::new();
                let mut seen = HashSet::new();
                if let Some(contents) = shelf.get("contents").and_then(|v| v.as_array()) {
                    for item in contents {
                        if let Some(r) = item.get("musicResponsiveListItemRenderer") {
                            if let Some(t) = parse_responsive_item(r) {
                                if seen.insert(t.video_id.clone()) {
                                    items.push(MediaItem::from_track(t));
                                }
                            }
                        }
                    }
                }
                if !items.is_empty() {
                    shelves.push(Shelf { title, items });
                }
                return;
            }

            if let Some(nav) = map.get("musicNavigationButtonRenderer") {
                if let Some(m) = parse_mood_button(nav) {
                    if seen_moods.insert(m.title.clone()) {
                        moods.push(m);
                    }
                }
                return;
            }

            for v in map.values() {
                walk_browse(v, shelves, moods, seen_moods);
            }
        }
        Value::Array(arr) => {
            for item in arr {
                walk_browse(item, shelves, moods, seen_moods);
            }
        }
        _ => {}
    }
}

fn collect_grid_media_items(val: &Value, items: &mut Vec<MediaItem>, seen: &mut HashSet<String>) {
    match val {
        Value::Object(map) => {
            if let Some(r) = map.get("musicTwoRowItemRenderer") {
                if let Some(mi) = parse_two_row_media_item(r) {
                    // Skip "New playlist" creation tile (empty browseId & videoId)
                    let key = if !mi.browse_id.is_empty() {
                        mi.browse_id.clone()
                    } else {
                        mi.video_id.clone()
                    };
                    if !key.is_empty() && seen.insert(key) {
                        items.push(mi);
                    }
                }
                return;
            }
            for v in map.values() {
                collect_grid_media_items(v, items, seen);
            }
        }
        Value::Array(arr) => {
            for item in arr {
                collect_grid_media_items(item, items, seen);
            }
        }
        _ => {}
    }
}

fn extract_collection_header(
    val: &Value,
    title: &mut String,
    subtitle: &mut String,
    thumb: &mut String,
    header_artist: &mut String,
    header_artist_browse_id: &mut Option<String>,
) {
    match val {
        Value::Object(map) => {
            if let Some(h) = map
                .get("musicResponsiveHeaderRenderer")
                .or_else(|| map.get("musicDetailHeaderRenderer"))
            {
                if title.is_empty() {
                    *title = runs_text(h.get("title")).unwrap_or_default();
                }
                let strap = runs_text(h.pointer("/straplineTextOne"));
                let parts = runs_parts(h.get("subtitle"));
                if header_artist.is_empty() {
                    if let Some(ref s) = strap {
                        if !s.trim().is_empty() {
                            *header_artist = s.trim().to_string();
                        }
                    } else {
                        let (parsed_artist, _, _) = split_metadata_parts(&parts);
                        if !parsed_artist.is_empty() {
                            *header_artist = parsed_artist;
                        }
                    }
                }
                if header_artist_browse_id.is_none() {
                    if let Some(st) = h.pointer("/straplineTextOne") {
                        find_browse_id_by_page_type(st, "MUSIC_PAGE_TYPE_ARTIST", "UC", header_artist_browse_id);
                    }
                    if header_artist_browse_id.is_none() {
                        if let Some(sub) = h.get("subtitle") {
                            find_browse_id_by_page_type(sub, "MUSIC_PAGE_TYPE_ARTIST", "UC", header_artist_browse_id);
                        }
                    }
                }
                if subtitle.is_empty() {
                    let joined = parts.join(" • ");
                    *subtitle = match strap {
                        Some(s) if !joined.is_empty() => format!("{s} • {joined}"),
                        Some(s) => s,
                        None => joined,
                    };
                }
                if thumb.is_empty() {
                    let (_, hi) = extract_thumbnails(
                        h.pointer("/thumbnail/musicThumbnailRenderer/thumbnail")
                            .or_else(|| h.pointer("/thumbnail/croppedSquareThumbnailRenderer/thumbnail")),
                    );
                    *thumb = hi;
                }
                return;
            }
            for v in map.values() {
                extract_collection_header(v, title, subtitle, thumb, header_artist, header_artist_browse_id);
            }
        }
        Value::Array(arr) => {
            for v in arr {
                extract_collection_header(v, title, subtitle, thumb, header_artist, header_artist_browse_id);
            }
        }
        _ => {}
    }
}

#[allow(clippy::too_many_arguments)]
fn collect_tracks_recursive(
    val: &Value,
    tracks: &mut Vec<Track>,
    seen: &mut HashSet<String>,
    fallback_album: &str,
    fallback_thumb: &str,
    fallback_artist: &str,
    fallback_artist_browse_id: Option<&str>,
    fallback_album_browse_id: Option<&str>,
) {
    match val {
        Value::Object(map) => {
            if let Some(r) = map.get("musicResponsiveListItemRenderer") {
                if let Some(mut t) = parse_responsive_item(r) {
                    if t.thumbnail_url.is_empty() && !fallback_thumb.is_empty() {
                        t.thumbnail_url = fallback_thumb.to_string();
                        t.high_res_thumbnail_url = fallback_thumb.to_string();
                    }
                    if (t.artist.is_empty()
                        || is_generic_kind_token(&t.artist)
                        || t.artist.eq_ignore_ascii_case("artista desconocido")
                        || t.artist.eq_ignore_ascii_case("unknown artist"))
                        && !fallback_artist.is_empty()
                    {
                        t.artist = fallback_artist.to_string();
                    }
                    if t.artist_browse_id.is_none() {
                        if let Some(aid) = fallback_artist_browse_id {
                            t.artist_browse_id = Some(aid.to_string());
                        }
                    }
                    if t.artists.is_empty() && !t.artist.is_empty() {
                        t.artists.push(ArtistRef {
                            name: t.artist.clone(),
                            browse_id: t.artist_browse_id.clone(),
                        });
                    }
                    if t.album.is_none() && !fallback_album.is_empty() {
                        t.album = Some(fallback_album.to_string());
                    }
                    if t.album_browse_id.is_none() {
                        if let Some(albid) = fallback_album_browse_id {
                            t.album_browse_id = Some(albid.to_string());
                        }
                    }
                    if seen.insert(t.video_id.clone()) {
                        tracks.push(t);
                    }
                }
                return;
            }
            for v in map.values() {
                collect_tracks_recursive(
                    v,
                    tracks,
                    seen,
                    fallback_album,
                    fallback_thumb,
                    fallback_artist,
                    fallback_artist_browse_id,
                    fallback_album_browse_id,
                );
            }
        }
        Value::Array(arr) => {
            for v in arr {
                collect_tracks_recursive(
                    v,
                    tracks,
                    seen,
                    fallback_album,
                    fallback_thumb,
                    fallback_artist,
                    fallback_artist_browse_id,
                    fallback_album_browse_id,
                );
            }
        }
        _ => {}
    }
}

fn parse_mood_button(nav: &Value) -> Option<MoodChip> {
    let title = runs_text(nav.get("buttonText"))?;
    let browse_id = nav
        .pointer("/clickCommand/browseEndpoint/browseId")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let params = nav
        .pointer("/clickCommand/browseEndpoint/params")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let color_u32 = nav
        .pointer("/solid/leftStripeColor")
        .and_then(|v| v.as_u64())
        .unwrap_or(0xFF60CDFF) as u32;
    let r = (color_u32 >> 16) & 0xFF;
    let g = (color_u32 >> 8) & 0xFF;
    let b = color_u32 & 0xFF;
    let color_hex = format!("#{r:02X}{g:02X}{b:02X}");

    Some(MoodChip {
        title,
        color_hex,
        browse_id,
        params,
    })
}

/// Parses `musicTwoRowItemRenderer` as EITHER a playable track OR a browsable playlist/album!
fn parse_two_row_media_item(item: &Value) -> Option<MediaItem> {
    let title = runs_text(item.get("title"))?;
    let subtitle_parts = runs_parts(item.get("subtitle"));
    let (artist, _album, duration_text) = split_metadata_parts(&subtitle_parts);
    let subtitle = if !subtitle_parts.is_empty() {
        subtitle_parts.join(" • ")
    } else {
        artist.clone()
    };
    let duration_secs = parse_duration_text(&duration_text);
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(item.pointer("/thumbnailRenderer/musicThumbnailRenderer/thumbnail"));
    let (artist_browse_id, album_browse_id) = extract_artist_and_album_browse_ids(item);
    let artists = extract_artists_from_item(item);

    // Check if it has a direct watchEndpoint videoId (song/video)
    if let Some(vid) = item
        .pointer("/navigationEndpoint/watchEndpoint/videoId")
        .and_then(|v| v.as_str())
    {
        return Some(MediaItem {
            kind: "track".into(),
            video_id: vid.to_string(),
            browse_id: String::new(),
            artist_browse_id: artist_browse_id.or_else(|| artists.first().and_then(|a| a.browse_id.clone())),
            album_browse_id,
            artists,
            title,
            subtitle,
            artist,
            duration_secs,
            duration_text,
            thumbnail_url,
            high_res_thumbnail_url,
            is_explicit: has_explicit_badge(item),
        });
    }

    // Otherwise check browseEndpoint (playlist or album!)
    if let Some(bid) = item
        .pointer("/navigationEndpoint/browseEndpoint/browseId")
        .and_then(|v| v.as_str())
    {
        let page_type = item
            .pointer("/navigationEndpoint/browseEndpoint/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let kind = if page_type.contains("ALBUM") || bid.starts_with("MPREb") {
            "album"
        } else if page_type.contains("ARTIST")
            || page_type.contains("USER_CHANNEL")
            || page_type.contains("PODCAST")
        {
            return None;
        } else {
            "playlist"
        };

        return Some(MediaItem {
            kind: kind.into(),
            video_id: String::new(),
            browse_id: bid.to_string(),
            artist_browse_id: artist_browse_id.or_else(|| artists.first().and_then(|a| a.browse_id.clone())),
            album_browse_id: if kind == "album" { Some(bid.to_string()) } else { album_browse_id },
            artists,
            title,
            subtitle,
            artist,
            duration_secs: 0.0,
            duration_text: String::new(),
            thumbnail_url,
            high_res_thumbnail_url,
            is_explicit: has_explicit_badge(item),
        });
    }

    // Fallback: play overlay watchEndpoint (e.g. radio mix card)
    if let Some(vid) = item
        .pointer("/thumbnailOverlay/musicItemThumbnailOverlayRenderer/content/musicPlayButtonRenderer/playNavigationEndpoint/watchEndpoint/videoId")
        .and_then(|v| v.as_str())
    {
        return Some(MediaItem {
            kind: "track".into(),
            video_id: vid.to_string(),
            browse_id: String::new(),
            artist_browse_id: artist_browse_id.or_else(|| artists.first().and_then(|a| a.browse_id.clone())),
            album_browse_id,
            artists,
            title,
            subtitle,
            artist,
            duration_secs,
            duration_text,
            thumbnail_url,
            high_res_thumbnail_url,
            is_explicit: has_explicit_badge(item),
        });
    }

    None
}

fn is_generic_kind_token(token: &str) -> bool {
    let lower = token.trim().to_lowercase();
    matches!(
        lower.as_str(),
        "song"
            | "canción"
            | "música"
            | "video"
            | "vídeo"
            | "single"
            | "sencillo"
            | "ep"
            | "album"
            | "álbum"
            | "artist"
            | "artista"
            | "playlist"
            | "chanson"
            | "artiste"
            | "titel"
            | "künstler"
            | "brano"
            | "曲"
            | "アーティスト"
            | "アルバム"
            | "プレイリスト"
            | "노래"
            | "아티스트"
            | "앨범"
            | "재생목록"
            | "песня"
            | "исполнитель"
            | "альбом"
            | "плейлист"
            | "أغنية"
            | "فنان"
            | "ألبوم"
            | "قائمة تشغيل"
            | "गाना"
            | "कलाकार"
            | "एल्बम"
            | "प्लेलिस्ट"
            | "şarkı"
            | "sanatçı"
            | "albüm"
            | "çalma listesi"
            | "utwór"
            | "wykonawca"
            | "playlista"
            | "nummer"
            | "artiest"
            | "afspeellijst"
            | "lagu"
            | "artis"
            | "bài hát"
            | "nghệ sĩ"
            | "danh sách phát"
            | "เพลง"
            | "ศิลปิน"
            | "อัลบั้ม"
            | "เพลย์ลิสต์"
            | "пісня"
            | "виконавець"
            | "список відтворення"
            | "歌曲"
            | "艺人"
            | "藝人"
            | "专辑"
            | "專輯"
            | "播放列表"
            | "播放清單"
    )
}

fn clean_browsable_subtitle_parts(parts: &[String]) -> String {
    let filtered: Vec<&str> = parts
        .iter()
        .map(|s| s.trim())
        .filter(|s| !s.is_empty() && !is_generic_kind_token(s))
        .collect();
    filtered.join(" • ")
}

fn parse_card_shelf(card: &Value) -> Option<Track> {
    let title = runs_text(card.get("title"))?;
    let subtitle_parts = runs_parts(card.get("subtitle"));
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(card.pointer("/thumbnail/musicThumbnailRenderer/thumbnail"));
    let (artist_browse_id, album_browse_id) = extract_artist_and_album_browse_ids(card);
    let artists = extract_artists_from_item(card);

    // 1. Check direct browseEndpoint on card title / onTap (Top Result Artist, Album, or Playlist!)
    let browse_ep = card
        .pointer("/title/runs/0/navigationEndpoint/browseEndpoint")
        .or_else(|| card.pointer("/onTap/browseEndpoint"));
    if let Some(be) = browse_ep {
        if let Some(browse_id) = be.get("browseId").and_then(|v| v.as_str()) {
            let page_type = be
                .pointer("/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
                .and_then(|v| v.as_str())
                .unwrap_or("");
            if page_type.contains("USER_CHANNEL") || page_type.contains("PODCAST") {
                return None;
            }
            let kind = if page_type.contains("ARTIST") || (page_type.is_empty() && browse_id.starts_with("UC")) {
                Some("artist")
            } else if page_type.contains("ALBUM") || browse_id.starts_with("MPREb") {
                Some("album")
            } else if page_type.contains("PLAYLIST") || browse_id.starts_with("VL") || browse_id.starts_with("PL") {
                Some("playlist")
            } else {
                None
            };

            if let Some(kind) = kind {
                let bid = browse_id.to_string();
                let artist = clean_browsable_subtitle_parts(&subtitle_parts);
                return Some(Track {
                    video_id: String::new(),
                    set_video_id: None,
                    browse_id: Some(bid.clone()),
                    item_kind: Some(kind.to_string()),
                    artist_browse_id: if kind == "artist" {
                        Some(bid.clone())
                    } else {
                        artist_browse_id.or_else(|| artists.first().and_then(|a| a.browse_id.clone()))
                    },
                    album_browse_id: if kind == "album" { Some(bid) } else { album_browse_id },
                    artists,
                    title,
                    artist,
                    album: None,
                    duration_secs: 0.0,
                    duration_text: String::new(),
                    thumbnail_url,
                    high_res_thumbnail_url,
                    is_explicit: has_explicit_badge(card),
                });
            }
        }
    }

    // 2. Otherwise check playable song/video watchEndpoint
    let video_id = card
        .pointer("/title/runs/0/navigationEndpoint/watchEndpoint/videoId")
        .or_else(|| card.pointer("/onTap/watchEndpoint/videoId"))
        .or_else(|| card.pointer("/buttons/0/buttonRenderer/command/watchEndpoint/videoId"))
        .and_then(|v| v.as_str())?
        .to_string();

    let (artist, album, duration_text) = split_metadata_parts(&subtitle_parts);
    let duration_secs = parse_duration_text(&duration_text);

    Some(Track {
        video_id,
        set_video_id: None,
        browse_id: None,
        item_kind: Some("song".to_string()),
        artist_browse_id: artist_browse_id.or_else(|| artists.first().and_then(|a| a.browse_id.clone())),
        album_browse_id,
        artists,
        title,
        artist,
        album,
        duration_secs,
        duration_text,
        thumbnail_url,
        high_res_thumbnail_url,
        is_explicit: has_explicit_badge(card),
    })
}

fn parse_browsable_search_item(item: &Value) -> Option<Track> {
    let be = item
        .pointer("/navigationEndpoint/browseEndpoint")
        .or_else(|| {
            item.pointer("/flexColumns/0/musicResponsiveListItemFlexColumnRenderer/text/runs/0/navigationEndpoint/browseEndpoint")
        })?;
    let browse_id = be.get("browseId").and_then(|v| v.as_str())?.to_string();
    let page_type = be
        .pointer("/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    if page_type.contains("USER_CHANNEL") || page_type.contains("PODCAST") {
        return None;
    }
    let kind = if page_type.contains("ARTIST") || (page_type.is_empty() && browse_id.starts_with("UC")) {
        "artist"
    } else if page_type.contains("ALBUM") || browse_id.starts_with("MPREb") || browse_id.starts_with("OLAK") {
        "album"
    } else if page_type.contains("PLAYLIST")
        || browse_id.starts_with("VL")
        || browse_id.starts_with("PL")
        || browse_id.starts_with("RDCLAK")
    {
        "playlist"
    } else {
        return None;
    };

    let cols = item.get("flexColumns").and_then(|v| v.as_array())?;
    let title = cols
        .first()
        .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
        .and_then(|v| runs_text(Some(v)))?;

    let mut meta_parts = Vec::new();
    for col in cols.iter().skip(1) {
        if let Some(txt) = col.pointer("/musicResponsiveListItemFlexColumnRenderer/text") {
            meta_parts.extend(runs_parts(Some(txt)));
        }
    }
    let artist = clean_browsable_subtitle_parts(&meta_parts);
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(item.pointer("/thumbnail/musicThumbnailRenderer/thumbnail"));

    let (artist_browse_id, album_browse_id) = extract_artist_and_album_browse_ids(item);
    let artists = extract_artists_from_item(item);

    Some(Track {
        video_id: String::new(),
        set_video_id: None,
        browse_id: Some(browse_id.clone()),
        item_kind: Some(kind.to_string()),
        artist_browse_id: if kind == "artist" {
            Some(browse_id.clone())
        } else {
            artist_browse_id.or_else(|| artists.first().and_then(|a| a.browse_id.clone()))
        },
        album_browse_id: if kind == "album" { Some(browse_id) } else { album_browse_id },
        artists,
        title,
        artist,
        album: None,
        duration_secs: 0.0,
        duration_text: String::new(),
        thumbnail_url,
        high_res_thumbnail_url,
        is_explicit: has_explicit_badge(item),
    })
}

pub(crate) fn parse_responsive_item(item: &Value) -> Option<Track> {
    let video_id = item
        .pointer("/playlistItemData/videoId")
        .or_else(|| item.pointer("/navigationEndpoint/watchEndpoint/videoId"))
        .or_else(|| {
            item.pointer("/overlay/musicItemThumbnailOverlayRenderer/content/musicPlayButtonRenderer/playNavigationEndpoint/watchEndpoint/videoId")
        })
        .or_else(|| {
            item.pointer("/flexColumns/0/musicResponsiveListItemFlexColumnRenderer/text/runs/0/navigationEndpoint/watchEndpoint/videoId")
        })
        .and_then(|v| v.as_str())?
        .to_string();

    let set_video_id = item
        .pointer("/playlistItemData/playlistSetVideoId")
        .and_then(|v| v.as_str())
        .map(|s| s.to_string())
        .or_else(|| extract_remove_set_video_id(item));

    let cols = item.get("flexColumns").and_then(|v| v.as_array())?;
    let title = cols
        .first()
        .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
        .and_then(|v| runs_text(Some(v)))?;

    let mut meta_parts = Vec::new();
    for col in cols.iter().skip(1) {
        if let Some(txt) = col.pointer("/musicResponsiveListItemFlexColumnRenderer/text") {
            meta_parts.extend(runs_parts(Some(txt)));
        }
    }

    let (artist, album, mut duration_text) = split_metadata_parts(&meta_parts);
    if duration_text.is_empty() {
        if let Some(fixed) = item
            .pointer("/fixedColumns/0/musicResponsiveListItemFixedColumnRenderer/text")
            .and_then(|v| runs_text(Some(v)))
        {
            duration_text = fixed;
        }
    }
    let duration_secs = parse_duration_text(&duration_text);
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(item.pointer("/thumbnail/musicThumbnailRenderer/thumbnail"));
    let (artist_browse_id, album_browse_id) = extract_artist_and_album_browse_ids(item);
    let artists = extract_artists_from_item(item);

    Some(Track {
        video_id,
        set_video_id,
        browse_id: None,
        item_kind: Some("song".to_string()),
        artist_browse_id: artist_browse_id.or_else(|| artists.first().and_then(|a| a.browse_id.clone())),
        album_browse_id,
        artists,
        title,
        artist,
        album,
        duration_secs,
        duration_text,
        thumbnail_url,
        high_res_thumbnail_url,
        is_explicit: has_explicit_badge(item),
    })
}

fn extract_remove_set_video_id(item: &Value) -> Option<String> {
    let menu = item.pointer("/menu/menuRenderer/items")?;
    let mut found = None;
    find_remove_set_video_id_recursive(menu, &mut found);
    found
}

fn find_remove_set_video_id_recursive(val: &Value, out: &mut Option<String>) {
    if out.is_some() {
        return;
    }
    match val {
        Value::Object(map) => {
            if map.get("action").and_then(|v| v.as_str()) == Some("ACTION_REMOVE_VIDEO") {
                if let Some(svid) = map.get("setVideoId").and_then(|v| v.as_str()) {
                    if !svid.is_empty() {
                        *out = Some(svid.to_string());
                        return;
                    }
                }
            }
            for v in map.values() {
                find_remove_set_video_id_recursive(v, out);
                if out.is_some() {
                    return;
                }
            }
        }
        Value::Array(arr) => {
            for v in arr {
                find_remove_set_video_id_recursive(v, out);
                if out.is_some() {
                    return;
                }
            }
        }
        _ => {}
    }
}

/// Extracts ALL individual collaborating artists `(name, browse_id)` from an InnerTube item's metadata runs.
fn extract_artists_from_item(item: &Value) -> Vec<ArtistRef> {
    let mut out = Vec::new();
    let mut seen = HashSet::new();
    for key in ["flexColumns", "subtitle", "longBylineText", "shortBylineText"] {
        if let Some(sub) = item.get(key) {
            collect_artist_runs_recursive(sub, &mut out, &mut seen);
        }
    }
    out
}

fn collect_artist_runs_recursive(val: &Value, out: &mut Vec<ArtistRef>, seen: &mut HashSet<String>) {
    match val {
        Value::Object(map) => {
            if let Some(text) = map.get("text").and_then(|v| v.as_str()) {
                if let Some(be) = val.pointer("/navigationEndpoint/browseEndpoint") {
                    if let Some(bid) = be.get("browseId").and_then(|v| v.as_str()) {
                        let pt = be
                            .pointer("/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
                            .and_then(|v| v.as_str())
                            .unwrap_or("");
                        if pt == "MUSIC_PAGE_TYPE_ARTIST"
                            || (pt.is_empty() && bid.starts_with("UC"))
                        {
                            let clean = text.trim();
                            if !clean.is_empty() && seen.insert(bid.to_string()) {
                                out.push(ArtistRef {
                                    name: clean.to_string(),
                                    browse_id: Some(bid.to_string()),
                                });
                            }
                            return;
                        }
                    }
                }
            }
            for v in map.values() {
                collect_artist_runs_recursive(v, out, seen);
            }
        }
        Value::Array(arr) => {
            for v in arr {
                collect_artist_runs_recursive(v, out, seen);
            }
        }
        _ => {}
    }
}

/// Extracts `(artist_browse_id, album_browse_id)` from any InnerTube item's text runs and context menu.
fn extract_artist_and_album_browse_ids(item: &Value) -> (Option<String>, Option<String>) {
    let mut artist_id = None;
    let mut album_id = None;
    for key in ["flexColumns", "subtitle", "longBylineText", "shortBylineText", "menu"] {
        if let Some(sub) = item.get(key) {
            if artist_id.is_none() {
                find_browse_id_by_page_type(sub, "MUSIC_PAGE_TYPE_ARTIST", "UC", &mut artist_id);
            }
            if album_id.is_none() {
                find_browse_id_by_page_type(sub, "MUSIC_PAGE_TYPE_ALBUM", "MPREb", &mut album_id);
            }
            if artist_id.is_some() && album_id.is_some() {
                break;
            }
        }
    }
    (artist_id, album_id)
}

fn find_browse_id_by_page_type(
    val: &Value,
    expected_page_type: &str,
    prefix_hint: &str,
    out: &mut Option<String>,
) {
    if out.is_some() {
        return;
    }
    match val {
        Value::Object(map) => {
            if let Some(be) = map.get("browseEndpoint") {
                if let Some(bid) = be.get("browseId").and_then(|v| v.as_str()) {
                    let pt = be
                        .pointer("/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
                        .and_then(|v| v.as_str())
                        .unwrap_or("");
                    if pt == expected_page_type
                        || (pt.is_empty() && !prefix_hint.is_empty() && bid.starts_with(prefix_hint))
                    {
                        *out = Some(bid.to_string());
                        return;
                    }
                }
            }
            for v in map.values() {
                find_browse_id_by_page_type(v, expected_page_type, prefix_hint, out);
                if out.is_some() {
                    return;
                }
            }
        }
        Value::Array(arr) => {
            for v in arr {
                find_browse_id_by_page_type(v, expected_page_type, prefix_hint, out);
                if out.is_some() {
                    return;
                }
            }
        }
        _ => {}
    }
}

fn runs_text(val: Option<&Value>) -> Option<String> {
    let runs = val?.get("runs")?.as_array()?;
    let joined: String = runs
        .iter()
        .filter_map(|r| r.get("text").and_then(|t| t.as_str()))
        .collect();
    let trimmed = joined.trim();
    if trimmed.is_empty() {
        None
    } else {
        Some(trimmed.to_string())
    }
}

fn runs_parts(val: Option<&Value>) -> Vec<String> {
    let Some(runs) = val.and_then(|v| v.get("runs")).and_then(|v| v.as_array()) else {
        return Vec::new();
    };
    let mut parts = Vec::new();
    let mut current = String::new();
    for run in runs {
        let Some(t) = run.get("text").and_then(|v| v.as_str()) else {
            continue;
        };
        if t.contains('•') {
            for (i, seg) in t.split('•').enumerate() {
                if i > 0 {
                    if !current.trim().is_empty() {
                        parts.push(current.trim().to_string());
                        current.clear();
                    }
                }
                current.push_str(seg);
            }
        } else {
            current.push_str(t);
        }
    }
    if !current.trim().is_empty() {
        parts.push(current.trim().to_string());
    }
    parts
}

pub(crate) fn split_metadata_parts(parts: &[String]) -> (String, Option<String>, String) {
    let mut filtered: Vec<String> = Vec::new();
    let mut deferred_years: Vec<String> = Vec::new();
    let mut duration = String::new();

    for p in parts {
        let trimmed = p.trim();
        if trimmed.is_empty() {
            continue;
        }
        if is_generic_kind_token(trimmed) {
            continue;
        }
        if is_duration_like(trimmed) {
            duration = trimmed.to_string();
            continue;
        }
        // Defer standalone 4-digit release years (e.g. "2024") so we don't drop albums/artists named "1989" if nothing else exists
        if trimmed.len() == 4 && trimmed.chars().all(|c| c.is_ascii_digit()) {
            deferred_years.push(trimmed.to_string());
            continue;
        }
        let lower = trimmed.to_lowercase();
        if lower.contains("plays")
            || lower.contains("reproducciones")
            || lower.contains("reproduções")
            || lower.contains("views")
            || lower.contains("vistas")
            || lower.contains("visualizaciones")
            || lower.contains("visualizações")
            || lower.contains("vues")
            || lower.contains("lectures")
            || lower.contains("aufrufe")
            || lower.contains("wiedergaben")
            || lower.contains("visualizzazioni")
            || lower.contains("riproduzioni")
            || lower.contains("выступлений")
            || lower.contains("просмотров")
            || lower.contains("прослушиваний")
            || lower.contains("回再生")
            || lower.contains("回視聴")
            || lower.contains("조회수")
            || lower.contains("회 재생")
            || lower.contains("次播放")
            || lower.contains("次观看")
            || lower.contains("次觀看")
            || lower.contains("monthly audience")
            || lower.contains("oyentes")
            || lower.contains("ouvintes")
            || lower.contains("auditeurs")
            || lower.contains("hörer")
            || lower.contains("ascoltatori")
            || lower.contains("слушателей")
        {
            continue;
        }
        filtered.push(trimmed.to_string());
    }

    if filtered.is_empty() && !deferred_years.is_empty() {
        filtered = deferred_years;
    } else if filtered.len() == 1 && !duration.is_empty() && !deferred_years.is_empty() {
        filtered.push(deferred_years.remove(0));
    }

    let artist = filtered.first().cloned().unwrap_or_default();
    let album = filtered.get(1).cloned();
    (artist, album, duration)
}

fn is_duration_like(s: &str) -> bool {
    let parts: Vec<&str> = s.split(':').collect();
    (parts.len() == 2 || parts.len() == 3)
        && parts
            .iter()
            .all(|p| !p.is_empty() && p.chars().all(|c| c.is_ascii_digit()))
}

fn extract_thumbnails(thumb_obj: Option<&Value>) -> (String, String) {
    let arr = thumb_obj
        .and_then(|v| v.get("thumbnails"))
        .and_then(|v| v.as_array());
    let Some(arr) = arr else {
        return (String::new(), String::new());
    };
    let best = arr
        .last()
        .and_then(|t| t.get("url"))
        .and_then(|u| u.as_str())
        .unwrap_or("")
        .to_string();
    let hi_res = upgrade_thumbnail_url(&best);
    (best, hi_res)
}

fn upgrade_thumbnail_url(url: &str) -> String {
    if let Some(idx) = url.find("=w") {
        let base = &url[..idx];
        return format!("{base}=w544-h544-l90-rj");
    }
    url.to_string()
}

/// Preserves widescreen artist banners at crisp hero resolution (up to 1440x600 with smart face framing `-p-`).
pub(crate) fn upgrade_artist_banner_url(url: &str) -> String {
    if let Some(idx) = url.find("=w") {
        let base = &url[..idx];
        let digits: String = url[idx + 2..]
            .chars()
            .take_while(|c| c.is_ascii_digit())
            .collect();
        // If Google CDN already returned a wide high-res banner (>= 1000px wide), keep it verbatim!
        if let Ok(width) = digits.parse::<u32>() {
            if width >= 1000 {
                return url.to_string();
            }
        }
        return format!("{base}=w1440-h600-p-l90-rj");
    }
    url.to_string()
}

pub(crate) fn has_explicit_badge(val: &Value) -> bool {
    fn check_badge_array(arr: &[Value]) -> bool {
        arr.iter().any(|b| {
            b.pointer("/musicInlineBadgeRenderer/icon/iconType")
                .and_then(|v| v.as_str())
                == Some("MUSIC_EXPLICIT_BADGE")
        })
    }
    for key in ["badges", "subtitleBadges"] {
        if let Some(arr) = val.get(key).and_then(|v| v.as_array()) {
            if check_badge_array(arr) {
                return true;
            }
        }
    }
    false
}
