# Microsoft Store Publishing Guide — Sonor

This repository is pre-configured with the legal documents, multi-language localization (20 top Microsoft Store languages), visual assets, and MSIX manifest needed to submit **Sonor** to the **Microsoft Store** via [Microsoft Partner Center](https://partner.microsoft.com/dashboard).

---

## 1. Required Partner Center URLs (Ready to Copy & Paste)

| Partner Center Field | Value |
| --- | --- |
| **Website / Home page** | `https://github.com/mauneven/sonor` |
| **Support contact / URL** | `https://github.com/mauneven/sonor/issues` |
| **Privacy Policy URL** *(Mandatory — Policy 10.5.1)* | `https://github.com/mauneven/sonor/blob/main/PRIVACY.md` |
| **Terms of Use / License URL** | `https://github.com/mauneven/sonor/blob/main/TERMS.md` |
| **Open Source License** | MIT (`https://github.com/mauneven/sonor/blob/main/LICENSE`) |

---

## 2. Store Visual Assets (Pre-Generated in `app/Assets/Store/`)

All required PNG assets are already generated cleanly from `app/Assets/Sonor.svg`:

- `StoreListingIcon300x300.png` (`300×300`) — Upload in Partner Center → **Store listings → Store logos**.
- `StoreLogo.png` (`50×50`) & `StoreLogo.scale-200.png` (`100×100`)
- `Square44x44Logo.png` (`44×44`), `Square44x44Logo.scale-200.png` (`88×88`), `targetsize-48_altform-unplated.png`, `targetsize-256_altform-unplated.png`
- `Square150x150Logo.png` (`150×150`) & `Square150x150Logo.scale-200.png` (`300×300`)
- `Wide310x150Logo.png` (`310×150`) & `Wide310x150Logo.scale-200.png` (`620×300`)
- `SplashScreen.scale-200.png` (`1240×600`)

---

## 3. Packaging as MSIX for Microsoft Store

1. **Reserve App Name** in Microsoft Partner Center (e.g., `Sonor` or `Sonor Music Player`).
2. **Associate with Store**:
   - In Partner Center → **Product Identity**, copy your assigned `Package/Identity/Name`, `Publisher`, and `PublisherDisplayName`.
   - Update those three values in `app/Package.appxmanifest` (or use Visual Studio → *Right-click `Sonor.csproj` → Package and Publish → Associate App with the Store*).
3. **Build the Release Rust Core + MSIX Package**:
   ```powershell
   cd core
   cargo build --release
   cd ..\app
   dotnet publish Sonor.csproj -c Release -p:Platform=x64 -p:WindowsPackageType=MSIX -p:GenerateAppxPackageOnBuild=true
   ```
4. **Verify Locally with WACK**:
   - Run the **Windows App Certification Kit (WACK)** against the generated `.msix` / `.msixbundle` before uploading to Partner Center.

---

## 4. Partner Center Submission Notes (Policy Compliance)

- **Category**: *Music* (Entertainment / Music).
- **Supported Languages**: All 20 top Store languages are included (`en`, `es`, `pt`, `zh-CN`, `zh-TW`, `fr`, `de`, `it`, `ja`, `ko`, `ru`, `ar`, `hi`, `tr`, `pl`, `nl`, `id`, `vi`, `th`, `uk`) and declared in `app/Package.appxmanifest`.
- **Policy 11.2 (Clear Independent Branding)**: In your Store description, clearly state that Sonor is an **independent, open-source third-party client** and is **not affiliated with or endorsed by Google LLC or YouTube**.
- **IARC Age Rating**: Select *Reference, News, or Educational / Utility / Music streaming*; note that music catalogs may include explicit lyrics (streamed from third-party service).
- **Notes for Certification**: Mention that Sonor can be tested immediately **without signing in** (Home, Explore, Search, Playback, Lyrics, and Queue all work as guest), and optional Google sign-in unlocks personal library features.
