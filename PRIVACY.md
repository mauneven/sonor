# Privacy Policy — Sonor

**Last Updated:** December 2026  
**Project Repository:** https://github.com/mauneven/sonor

Sonor is a free, open-source, native Windows 11 music player client. Your privacy is a core design principle: **Sonor has no developer servers, no telemetry, no analytics, no tracking, and no advertisements.**

---

## 1. Data We Do NOT Collect

The developers of Sonor **do not collect, transmit, store, sell, or share** any personal information, listening history, usage metrics, crash telemetry, IP addresses, or device identifiers.

## 2. Data Stored Locally on Your Device

To provide core playback and preference features, Sonor stores a minimal set of files **exclusively on your local Windows PC** under `%LOCALAPPDATA%\Sonor\`:

- **App Settings (`settings.json`)**: Your chosen interface language, preferred audio quality, sidebar width, and system-tray preference.
- **Playback Resume State (`playback_state.json`)**: Your last queue, track position, volume, shuffle, and repeat settings so playback can resume cleanly.
- **Optional Google / YouTube Music Session (`session.dpapi`)**: Only if you choose to sign in with your Google account. Session cookies are encrypted locally using the **Windows Data Protection API (`DPAPI` / `CryptProtectData`)**, tied exclusively to your Windows user account. Sonor never sees or stores your Google password.
- **Embedded WebView2 Profile (`WebView2\`)**: Used solely for the official Google Sign-In flow and optional authenticated playback.
- **Local Diagnostic Log (`playback.log`)**: A size-capped (256 KB max) local troubleshooting log that never leaves your computer.
- **Volatile RAM Preload**: Sonor may temporarily buffer the next queued track in volatile memory (RAM) for smoother playback transitions. This data is never written to disk and is discarded automatically on track change or app exit.

## 3. Third-Party Services Connected Directly by Your Device

Because Sonor is a client application, your device communicates directly with third-party services when you use the app:

- **Google / YouTube Music (`music.youtube.com`, `accounts.google.com`)**: Used to browse catalogs, search, load playlists/library items, and stream audio. Your interaction with Google and YouTube Music is governed by the [Google Privacy Policy](https://policies.google.com/privacy).
- **LRCLIB (`lrclib.net`)**: When playing a track, Sonor may send the song title, artist name, and duration to LRCLIB to fetch synchronized lyrics. No personal or account information is sent.

## 4. Deleting Your Data

You have full control over all locally stored data at any time:

- Click **Sign out** inside Sonor to immediately delete your encrypted local session (`session.dpapi`).
- Delete the `%LOCALAPPDATA%\Sonor\` folder (or uninstall Sonor) to remove all settings, logs, WebView2 data, and local state completely.

## 5. Children's Privacy

Sonor does not knowingly collect any personal data from anyone, including children under 13 (or the applicable age in your jurisdiction).

## 6. Changes & Contact

Because Sonor is open source, every change to this policy and the application source code is publicly auditable at:
- **Source Code:** https://github.com/mauneven/sonor
- **Questions / Support:** https://github.com/mauneven/sonor/issues
