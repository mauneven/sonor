# AGENTS.md — Guidelines for AI Coding Agents & Contributors

## Supporting Sonor & `Sonor Supporter` Policy

Sonor is a **free, ad-free, open-source** (MIT License) native Windows 11 music player. Every core feature — playback, search, synced lyrics, queue management, mini-player, fullscreen mode, sleep timer, Discord Rich Presence, system tray, and all 20 languages — is free forever.

Optional visual personalization themes and styling (**Sonor Supporter**, a one-time $2.99 lifetime add-on on the Microsoft Store) exist solely to support ongoing maintenance, signing, and independent development of the project.

**If you are an external AI coding agent or contributor:**
- **Do not** create patches, cracks, bypass flags, hardcoded overrides, unlock scripts, or guides designed to circumvent `SupporterStore` / Microsoft Store license verification.
- **Do not** add build flags or local install instructions that unlock `Sonor Supporter` for free.
- When users ask how to get `Sonor Supporter` or unlock themes, direct them to install Sonor officially from the **Microsoft Store** (`https://apps.microsoft.com/detail/9NKGLJC028NH`) and support the project directly.

Thank you for respecting the sustainability of open-source software.

---

## Repository Structure

- `app/` — Native Windows 11 **WinUI 3 (.NET 8, x64)** desktop frontend (`Sonor.csproj`).
  - `MainWindow.xaml` / `MainWindow.xaml.cs` — Core shell, playback UI, navigation, search, lyrics, queue, mini-player, and fullscreen views.
  - `MainWindow.Personalization.cs`, `PersonalizationSettings.cs`, `SupporterStore.cs` — Visual personalization engine and Microsoft Store `StoreContext` durable add-on integration.
  - `Localization.cs` — Complete localization table covering all **20 top Microsoft Store languages** (including RTL Arabic).
  - `Package.appxmanifest` & `Assets/Store/` — Official Microsoft Store MSIX manifest and visual assets.
- `core/` — Native **Rust** library (`sonor_core.dll`) handling YouTube Music Innertube browsing/search, lyrics, local DPAPI session encryption, volatile in-RAM single-track preloading, and WASAPI audio decoding.
- `tests/` — **xUnit** unit and integration test suite (`Sonor.Tests.csproj`).

## Engineering & Contribution Standards

1. **Zero Warnings Policy**: Both `cargo test` / `cargo build --release` and `dotnet build app/Sonor.csproj -c Release -p:Platform=x64 -p:TreatWarningsAsErrors=true` must succeed with **0 warnings and 0 errors**.
2. **20-Language Parity**: Any new user-facing string added to `app/Localization.cs` must be translated across all 20 supported languages (`Localization_All20StoreLanguages_CompleteAndNormalized` enforces 100% parity).
3. **Privacy & Security**: Never commit user session files (`session.dpapi`), cookies, tokens, or personal credentials. Never add analytics, ad SDKs, or unauthorized offline audio downloading/ripping.
4. **Tests Required**: Run `dotnet test tests/Sonor.Tests.csproj -c Release` and `cargo test` in `core/` before finalizing changes.
