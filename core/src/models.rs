use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SearchFilter {
    Songs,
    All,
    Artists,
    Albums,
    Playlists,
}

impl SearchFilter {
    pub fn parse(s: &str) -> Self {
        match s.trim().to_lowercase().as_str() {
            "all" | "todo" => SearchFilter::All,
            "artists" | "artistas" => SearchFilter::Artists,
            "albums" | "albumes" => SearchFilter::Albums,
            "playlists" => SearchFilter::Playlists,
            _ => SearchFilter::Songs,
        }
    }

    pub fn innertube_params(&self) -> Option<&'static str> {
        match self {
            SearchFilter::Songs => Some("EgWKAQIIAWoKEAkQBRAKEAMQBA%3D%3D"),
            SearchFilter::All => None,
            SearchFilter::Artists => Some("EgWKAQIgAWoKEAkQBRAKEAMQBA%3D%3D"),
            SearchFilter::Albums => Some("EgWKAQIYAWoKEAkQBRAKEAMQBA%3D%3D"),
            SearchFilter::Playlists => Some("EgeKAQQoAEABagoQCRADEAoQBRAE"),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AppSettings {
    /// "es" | "en" | "pt" ...
    #[serde(default = "default_language")]
    pub language: String,
    /// "max" | "high" | "normal" | "low"
    #[serde(default = "default_audio_quality")]
    pub audio_quality: String,
    #[serde(default = "default_sidebar_width")]
    pub sidebar_width: f64,
    #[serde(default = "default_close_to_tray")]
    pub close_to_tray: bool,
    #[serde(default)]
    pub discord_rpc: bool,
    #[serde(default)]
    pub discord_client_id: String,
    /// "left" (default) | "right" (reversed) | "bottom" (Spotify-style bottom bar)
    #[serde(default = "default_player_layout")]
    pub player_layout: String,
    /// "right" (default) | "left" (above playing cover)
    #[serde(default = "default_account_position")]
    pub account_position: String,
}

fn default_language() -> String {
    "en".into()
}

fn default_audio_quality() -> String {
    "max".into()
}

fn default_sidebar_width() -> f64 {
    392.0
}

fn default_close_to_tray() -> bool {
    true
}

fn default_player_layout() -> String {
    "left".into()
}

fn default_account_position() -> String {
    "right".into()
}

impl AppSettings {
    pub fn normalize(&mut self) {
        self.audio_quality = match self.audio_quality.trim().to_ascii_lowercase().as_str() {
            "low" => "low".into(),
            "normal" => "normal".into(),
            "high" => "high".into(),
            _ => default_audio_quality(),
        };
        self.player_layout = match self.player_layout.trim().to_ascii_lowercase().as_str() {
            "right" => "right".into(),
            "bottom" => "bottom".into(),
            _ => "left".into(),
        };
        self.account_position = match self.account_position.trim().to_ascii_lowercase().as_str() {
            "left" => "left".into(),
            _ => "right".into(),
        };
    }
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            language: default_language(),
            audio_quality: default_audio_quality(),
            sidebar_width: default_sidebar_width(),
            close_to_tray: default_close_to_tray(),
            discord_rpc: false,
            discord_client_id: String::new(),
            player_layout: default_player_layout(),
            account_position: default_account_position(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct ArtistRef {
    pub name: String,
    #[serde(default)]
    pub browse_id: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Track {
    pub video_id: String,
    #[serde(default)]
    pub set_video_id: Option<String>,
    #[serde(default)]
    pub browse_id: Option<String>,
    #[serde(default)]
    pub item_kind: Option<String>,
    #[serde(default)]
    pub artist_browse_id: Option<String>,
    #[serde(default)]
    pub album_browse_id: Option<String>,
    #[serde(default)]
    pub artists: Vec<ArtistRef>,
    pub title: String,
    pub artist: String,
    pub album: Option<String>,
    pub duration_secs: f64,
    pub duration_text: String,
    pub thumbnail_url: String,
    pub high_res_thumbnail_url: String,
    pub is_explicit: bool,
}

/// Unified item for carousels, library grids, and browse pages (playable track OR browsable playlist/album).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct MediaItem {
    /// "track" | "playlist" | "album"
    pub kind: String,
    pub video_id: String,
    pub browse_id: String,
    #[serde(default)]
    pub artist_browse_id: Option<String>,
    #[serde(default)]
    pub album_browse_id: Option<String>,
    #[serde(default)]
    pub artists: Vec<ArtistRef>,
    pub title: String,
    pub subtitle: String,
    pub artist: String,
    pub duration_secs: f64,
    pub duration_text: String,
    pub thumbnail_url: String,
    pub high_res_thumbnail_url: String,
    pub is_explicit: bool,
}

impl MediaItem {
    pub fn from_track(t: Track) -> Self {
        let subtitle = match &t.album {
            Some(a) if !a.is_empty() => format!("{} • {}", t.artist, a),
            _ => t.artist.clone(),
        };
        Self {
            kind: "track".into(),
            video_id: t.video_id,
            browse_id: String::new(),
            artist_browse_id: t.artist_browse_id,
            album_browse_id: t.album_browse_id,
            artists: t.artists,
            title: t.title,
            subtitle,
            artist: t.artist,
            duration_secs: t.duration_secs,
            duration_text: t.duration_text,
            thumbnail_url: t.thumbnail_url,
            high_res_thumbnail_url: t.high_res_thumbnail_url,
            is_explicit: t.is_explicit,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Shelf {
    pub title: String,
    pub items: Vec<MediaItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct MoodChip {
    pub title: String,
    pub color_hex: String,
    pub browse_id: String,
    pub params: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExploreData {
    pub moods: Vec<MoodChip>,
    pub shelves: Vec<Shelf>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LibraryData {
    pub playlists: Vec<MediaItem>,
    pub albums: Vec<MediaItem>,
    pub liked_tracks: Vec<Track>,
    #[serde(default)]
    pub uploaded_tracks: Vec<Track>,
    #[serde(default)]
    pub songs: Vec<Track>,
    #[serde(default)]
    pub artists: Vec<MediaItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CollectionDetail {
    pub playlist_id: String,
    pub is_editable: bool,
    #[serde(default)]
    pub is_album: bool,
    #[serde(default)]
    pub audio_playlist_id: Option<String>,
    #[serde(default)]
    pub is_saved_to_library: bool,
    pub title: String,
    pub subtitle: String,
    pub thumbnail_url: String,
    pub tracks: Vec<Track>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ArtistDetail {
    pub browse_id: String,
    pub name: String,
    pub description: String,
    pub subscribers: String,
    pub thumbnail_url: String,
    pub top_songs: Vec<Track>,
    pub shelves: Vec<Shelf>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AudioStreamCandidate {
    pub url: String,
    pub user_agent: String,
    pub cookie: Option<String>,
    pub origin: Option<String>,
    pub bitrate_kbps: u32,
    pub itag: u32,
    pub duration_secs: f64,
    pub content_length: Option<u64>,
    pub prefer_chunked: bool,
    pub is_default: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct LyricLine {
    pub time_secs: f64,
    pub text: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(tag = "kind", content = "data")]
pub enum LyricsState {
    Synced(Vec<LyricLine>),
    Plain(Vec<String>),
    Instrumental,
    NotFound,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct AccountSession {
    pub cookie: String,
    pub sapisid: String,
    pub account_name: String,
    pub account_handle: String,
    pub avatar_url: Option<String>,
    pub is_premium: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PublicAccountInfo {
    pub signed_in: bool,
    pub account_name: String,
    pub account_handle: String,
    pub avatar_url: Option<String>,
    pub is_premium: bool,
}

impl From<Option<&AccountSession>> for PublicAccountInfo {
    fn from(opt: Option<&AccountSession>) -> Self {
        match opt {
            Some(s) => Self {
                signed_in: true,
                account_name: s.account_name.clone(),
                account_handle: s.account_handle.clone(),
                avatar_url: s.avatar_url.clone(),
                is_premium: s.is_premium,
            },
            None => Self {
                signed_in: false,
                account_name: String::new(),
                account_handle: String::new(),
                avatar_url: None,
                is_premium: false,
            },
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PlaybackSnapshot {
    pub status: String,
    pub position_secs: f64,
    pub duration_secs: f64,
    pub track_ended: bool,
    pub bitrate_kbps: u32,
    pub error: Option<String>,
}

pub fn parse_duration_text(text: &str) -> f64 {
    let parts: Option<Vec<u64>> = text
        .trim()
        .split(':')
        .map(|p| p.trim().parse::<u64>().ok())
        .collect();
    match parts.as_deref() {
        Some(&[m, s]) => (m * 60 + s) as f64,
        Some(&[h, m, s]) => (h * 3600 + m * 60 + s) as f64,
        _ => 0.0,
    }
}
