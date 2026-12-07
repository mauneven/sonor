<p align="left">
  <img src="app/Assets/Sonor.svg" width="64" height="64" alt="Sonor icon" />
</p>

# Sonor

A fast, lightweight, genuinely native **Windows 11** YouTube Music client built with **WinUI 3 (Windows App SDK)** + a **100% Rust core engine** (`sonor_core.dll`).

## Highlights
- **Official Microsoft WinUI 3 Native UI (`app/`)**:
  - Real `MicaBackdrop` (Mica Alt), seamless integrated Windows 11 titlebar, and flush Windows 11 Media Player-inspired sidebar rail.
  - Authentic Fluent controls (`AutoSuggestBox` with instant click-to-play song suggestions, `SelectorBar`, `PersonPicture`, `Slider`, `MenuFlyout`, `Segoe UI Variable`, `Segoe Fluent Icons`).
  - Smooth GPU track-change animations and native Windows 11 System Media Transport Controls (`SMTC`).
  - **Multi-language**: Español, English, and Português (zero mixed-language UI, synced with YouTube Music results).
  - **Automatic Google Sign-In**: Integrated native `WebView2` login dialog that captures session cookies automatically and closes.
  - **Settings**: Audio quality selector (up to 256 kbps AAC for Premium accounts) and language switcher.
- **100% Rust Core Engine (`core/` → `sonor_core.dll`)**:
  - Pure Rust AAC/MP4 decoding (`symphonia`) + direct WASAPI output (`cpal`) with multi-tier stream fallback.
  - Native YouTube Music InnerTube API client: multi-page Home recommendations, Explore (moods, genres, charts, new releases), personal Library (Playlists, Albums, Liked Songs), Collection views, and Up Next Radio.
  - Real-time synced animated lyrics (`LRCLIB` + YouTube Music fallback).
  - Local Windows DPAPI (`CryptProtectData`) encrypted session storage.

## Legal, Privacy & Microsoft Store

- **Open Source License**: [MIT License](LICENSE)
- **Privacy Policy**: [PRIVACY.md](PRIVACY.md) *(Zero telemetry, zero developer servers, local DPAPI session encryption)*
- **Terms of Service**: [TERMS.md](TERMS.md) *(Independent open-source client; not affiliated with Google LLC or YouTube)*
- **Third-Party Open-Source Notices**: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
- **Microsoft Store Publishing Guide**: [STORE_PUBLISHING.md](STORE_PUBLISHING.md)

## Building from Source

```powershell
# 1. Build the Rust core engine
cd core
cargo build --release

# 2. Build the native WinUI 3 Windows 11 app
cd ..\app
dotnet build Sonor.csproj -c Release -p:Platform=x64
```

## Running Tests

```powershell
# Rust unit & live integration tests
cd core
cargo test

# C# xUnit unit & FFI integration tests
cd ..\tests
dotnet test Sonor.Tests.csproj
```

## License

MIT License — see [LICENSE](LICENSE).
