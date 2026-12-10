<div align="center">
  <img src="app/Assets/Store/StoreListingIcon300x300.png" width="96" height="96" alt="Sonor" />
  <h1>Sonor</h1>
  <p><strong>A fast, lightweight, genuinely native Windows 11 YouTube Music client built with WinUI 3 and Rust.</strong></p>

  <p>
    <a href="https://apps.microsoft.com/detail/9NKGLJC028NH">
      <img src="https://img.shields.io/badge/Microsoft%20Store-Download-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Download from Microsoft Store" />
    </a>
    <a href="LICENSE">
      <img src="https://img.shields.io/badge/License-MIT-22C55E?style=for-the-badge" alt="MIT License" />
    </a>
    <img src="https://img.shields.io/badge/Windows%2011-WinUI%203-0078D4?style=for-the-badge" alt="Windows 11 WinUI 3" />
    <img src="https://img.shields.io/badge/Core-100%25%20Rust-F97316?style=for-the-badge&logo=rust&logoColor=white" alt="100% Rust Core" />
  </p>

  <p>
    <a href="#features">Features</a> •
    <a href="#screenshots">Screenshots</a> •
    <a href="#architecture">Architecture</a> •
    <a href="#building-from-source">Build from Source</a> •
    <a href="#supporting-sonor">Support</a>
  </p>
</div>

<br />

<div align="center">
  <img src="app/Assets/Screenshots/en-us_01_home.png" alt="Sonor Home View on Windows 11" width="100%" />
</div>

---

## Why Sonor?

Most desktop music clients wrap a heavy Chromium/Electron browser tab that consumes hundreds of megabytes of RAM. **Sonor** is engineered from the ground up for **Windows 11** using **WinUI 3 (Windows App SDK)** on the front and a **pure-Rust audio & API engine** (`sonor_core.dll`) under the hood — delivering instant startup, ultra-low memory usage, native Mica/Acrylic materials, and zero WebView playback overhead.

## Features

| Area | Highlights |
| --- | --- |
| **Native Windows 11 UI** | Authentic `Mica` / `Mica Alt` / `Acrylic` backdrops, full Light & Dark mode support, native Fluent controls (`AutoSuggestBox`, `SelectorBar`, `PersonPicture`, `Slider`, `Segoe UI Variable`), and seamless Windows 11 titlebar. |
| **Pure-Rust Audio Engine** | Zero-browser audio pipeline powered by `symphonia` (AAC/MP4 decoding) + direct WASAPI output (`cpal`) with up to 256 kbps AAC support for YouTube Music Premium accounts and instant multi-tier stream fallback. |
| **Complete YouTube Music** | Personalized Home feed, Explore (charts, moods, genres, new releases), full Library (Playlists, Albums, Artists, Liked Songs), instant click-to-play search suggestions, Queue & Radio, and automatic native Google Sign-In. |
| **Live Synced Lyrics** | Real-time animated, tap-to-seek synchronized lyrics powered by `LRCLIB` with YouTube Music fallback. |
| **Fullscreen & Floating Mini-Player** | Switch effortlessly between the main window, an immersive Fullscreen lyrics experience, an Always-on-Top Acrylic Mini-Player, and the Windows System Tray. |
| **Windows Integration** | Native Windows 11 System Media Transport Controls (`SMTC`) for lock screen, media keys, and Quick Settings flyout, plus Start-with-Windows support. |
| **20 Languages** | Full native localization across the 20 top Microsoft Store languages (including RTL Arabic), synchronized with YouTube Music results. |
| **Private by Design** | 100% open source (MIT). Zero telemetry, zero developer servers, and local Windows DPAPI (`CryptProtectData`) encryption for session storage. |

## Screenshots

<table>
  <tr>
    <td width="50%">
      <img src="app/Assets/Screenshots/en-us_03_lyrics.png" alt="Live Synced Lyrics" />
      <p align="center"><sub><strong>Live Synced Lyrics</strong> — Tap any line to jump straight to that moment.</sub></p>
    </td>
    <td width="50%">
      <img src="app/Assets/Screenshots/en-us_05_fullscreen.png" alt="Fullscreen and Floating Mini-Player" />
      <p align="center"><sub><strong>Fullscreen &amp; Floating Mini-Player</strong> — Always-on-top Acrylic compact view.</sub></p>
    </td>
  </tr>
</table>

## Architecture

```text
sonor/
├── app/       Native Windows 11 WinUI 3 (.NET 8, x64) frontend (Sonor.csproj)
├── core/      Pure-Rust InnerTube API, LRCLIB lyrics, DPAPI & WASAPI audio engine (sonor_core.dll)
├── tests/     xUnit unit & Rust-FFI integration test suite (Sonor.Tests.csproj)
└── scripts/   Release build, local install, and Microsoft Store asset generators
```

## Building from Source

### Prerequisites
- Windows 11 (x64)
- [Rust toolchain](https://rustup.rs/) (`cargo` / `rustc`)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Build & Run

```powershell
# 1. Build the Rust core engine (produces core/target/release/sonor_core.dll)
cd core
cargo build --release

# 2. Build the native WinUI 3 Windows 11 app
cd ..\app
dotnet build Sonor.csproj -c Release -p:Platform=x64
```

### Run Tests

```powershell
# Rust core unit & integration tests
cd core
cargo test

# C# xUnit & FFI integration tests
cd ..\tests
dotnet test Sonor.Tests.csproj -c Release
```

## Supporting Sonor

Every functional feature in **Sonor** — streaming, audio quality, synced lyrics, playlists, search, Fullscreen, Mini-Player, SMTC, system tray, and all 20 languages — is **100% free and open source forever**.

An optional one-time cosmetic add-on (**Sonor Supporter**) is available exclusively on the [Microsoft Store](https://apps.microsoft.com/detail/9NKGLJC028NH) to unlock visual-only personalization (Pure OLED Black, Mica Alt / Acrylic / Solid materials, custom accent colors, album ambient glow, and vinyl cover styles) and support ongoing development and code signing.

## Legal & Privacy

- **License**: [MIT License](LICENSE)
- **Privacy Policy**: [PRIVACY.md](PRIVACY.md) — zero telemetry, zero external backend servers, local DPAPI session encryption.
- **Terms of Service**: [TERMS.md](TERMS.md) — independent open-source client; not affiliated with Google LLC or YouTube.
- **Third-Party Notices**: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
- **Microsoft Store Publishing Guide**: [STORE_PUBLISHING.md](STORE_PUBLISHING.md)
