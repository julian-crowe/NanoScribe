<div align="center">

<img src="docs/assets/logo.png" width="96" alt="NanoScribe Logo" />

<br />

# NanoScribe

**Fast, 100% offline AI voice dictation for Android and Windows 11.**
Runs completely locally on your device with **zero internet access**, powered by [Dmytro Karaush's `tinyasr`](https://github.com/dkaraush/tinyasr).

</div>

- **Zero Internet Access:** Android declares **no `INTERNET` permission** at all (enforced offline by the OS kernel); Windows makes zero network calls. Your voice never leaves your device.
- **Instant On-Device Speed:** Quantized INT4 Zipformer2 with ARM64 (`NEON` / `dotprod` / `i8mm`) and x64 (`AVX2` / `AVX-VNNI`) SIMD kernels—streams while you speak and finishes in milliseconds.
- **75 Languages, Still 100% Offline:** English (plus Spanish, Italian, and Portuguese) is built in out of the box. Import any other `.tzf.gz` language pack from your local files—no in-app downloader needed.
- **Verifiable Cloud Builds:** Official release APKs and Windows ZIPs are compiled directly from this public source code by GitHub Actions with `SHA256SUMS.txt`.

> **Quick Download:** Regular users do **not** need to build from source or run any scripts—grab the latest `NanoScribe-Android-*.apk` or `NanoScribe-Windows-*.zip` from [**Releases**](../../releases).

---

## App Showcase

<div align="center">

<a href="docs/assets/android-example-1.jpg"><img src="docs/assets/android-example-1.jpg" width="240" alt="NanoScribe Android floating button" /></a>
&nbsp;&nbsp;&nbsp;
<a href="docs/assets/android-example-2.jpg"><img src="docs/assets/android-example-2.jpg" width="240" alt="NanoScribe Android active dictation" /></a>

<br /><br />

<a href="docs/assets/windows-example-1.png"><img src="docs/assets/windows-example-1.png" width="640" alt="NanoScribe Windows 11 dictation" /></a>

<sub><i>Click any screenshot to view full resolution.</i></sub>

</div>

---

## Android App

NanoScribe floats a compact circular button over your existing keyboard (Gboard, SwiftKey, Samsung Keyboard, etc.) whenever a text box and keyboard are open—tap to speak, tap `✓` to insert.

### Features
- **Floating 2D-draggable hover button** that appears automatically when a text box + keyboard open and hides immediately when you close the keyboard (skips password fields).
- **60fps reactive waveform** with manual **`✕` (Cancel)** and **`✓` (Transcribe & Insert)** controls.
- **Keyboard-grade text insertion (Android 13+):** Uses `AccessibilityService.inputMethod.currentInputConnection.commitText()` directly, with automatic fallback to `ACTION_SET_TEXT` (with global placeholder-text stripping for WhatsApp/Telegram) and clipboard paste.
- **Pure native & battery-friendly:** 100% Kotlin + C++ JNI (`arm64-v8a`), big-core CPU affinity pinning, and automatic idle model unloading after 10 minutes.

### Why Permissions Are Required (Android)
| Permission | Why It's Needed |
| :--- | :--- |
| **Microphone (`RECORD_AUDIO`)** | Captures 16 kHz voice audio locally while recording. |
| **Accessibility Service** | Detects when a text box + keyboard open, draws the floating button via `TYPE_ACCESSIBILITY_OVERLAY` (so **"Appear on top" is not required** on modern Android), and inserts text at the cursor. |
| **Notifications (`POST_NOTIFICATIONS`)** | Displays Android's required short-lived foreground indicator while the mic is active (dismissed immediately when you stop). |
| **Internet (`INTERNET`)** | **NOT requested.** Verified offline by Android itself. |

### Android Setup
1. Download and install `NanoScribe-Android-*.apk` from [**Releases**](../../releases).
2. Open **NanoScribe** and grant **1. Microphone** and **2. Accessibility Service**.
3. *(Recommended on Samsung / One UI)* Tap **3. App Info → Battery → Unrestricted** so the OS doesn't put the service to sleep.

#### About Android's "Restricted Settings" (and How to Avoid It)
When an APK is installed from a browser or file manager, Android 13+ locks Accessibility behind **Restricted Settings** as a sideload precaution:
- **On-phone unlock (10 seconds):** Tap the greyed-out **NanoScribe** entry under *Settings → Accessibility → Installed apps* once, then go to *Settings → Apps → NanoScribe → ⋮ (top right) → Allow restricted settings*, and toggle Accessibility on.
- **Skip Restricted Settings completely using ADB:** Installing via USB or Wireless Debugging from a PC is treated as a trusted developer install and unlocks Accessibility immediately:
  ```bash
  adb install -r NanoScribe-Android-*.apk
  ```

---

## Windows 11 App

A lightweight `.NET 10` WPF desktop utility that stays quietly in the system tray with a minimal bottom-center HUD pill above your primary taskbar.

### Features
- **Global hold-to-talk hotkey (`Ctrl + Win`):** Hold to speak, release to paste into whichever text box currently has focus (Notepad, Chrome, Edge, VS Code, Word, chat apps, etc.).
- **Minimal HUD pill:** Ultra-thin idle capsule above the primary taskbar → expands into an 11-bar 60fps reactive waveform while recording → compact spinner while finalizing.
- **Subtle audio feedback:** In-memory synthesized start/stop chimes (toggleable).
- **Clipboard-safe pasting:** Saves your current clipboard, pastes via `SendInput`, and restores your previous clipboard automatically.
- **System tray & startup:** Includes a microphone picker, **Language** tray submenu, and **Start with Windows** toggle.

### Windows Setup & Permissions Notes
1. Download and extract `NanoScribe-Windows-*.zip` from [**Releases**](../../releases). *(Requires the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) if not already installed.)*
2. Run `NanoScribe.exe`, test **`Ctrl + Win`** in the built-in test box, and optionally enable **Start with Windows** (writes a standard per-user entry under `HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run`—no Administrator rights required).
- **Why it uses a low-level keyboard hook (`WH_KEYBOARD_LL`):** Standard Windows hotkeys cannot detect modifier-only press-and-hold (`Ctrl + Win`) or key release, nor suppress the Start Menu from popping up when `Win` is released.
- **Note on Administrator windows:** Because NanoScribe runs with standard user privileges, Windows security (UIPI) prevents pasting into elevated Administrator terminals unless NanoScribe is also run as Administrator.

---

## Adding Extra Languages (100% Offline, Both Platforms)

English (`en`), Spanish (`es`), Italian (`it`), and Portuguese (`pt`) are included by default. To add any of `tinyasr`'s **75 languages** without granting NanoScribe internet access:
1. Open [`dkaraush/tinyasr/models`](https://github.com/dkaraush/tinyasr/tree/main/models) in your normal web browser and download any `.tzf.gz` pack (e.g., `fr-de.tzf.gz`, `nl-sv-no-da-is-af.tzf.gz`, `ja.tzf.gz`).
2. Inside NanoScribe, click **Import Language Pack** and select the downloaded file.
3. NanoScribe extracts, validates, and auto-discovers every language inside the pack locally.

---

## Building from Source (Developers Only)

> **Note on `scripts/setup-tinyasr.ps1`:** End-users downloading from **Releases** do not need this script. It is only for developers building locally (and is used by GitHub Actions) to fetch the exact pinned `dkaraush/tinyasr` commit so builds are reproducible and immune to upstream breaking changes.

### 1. Fetch Pinned `tinyasr` Source & Models
```powershell
.\scripts\setup-tinyasr.ps1
```

### 2. Build Android APK (`arm64-v8a`)
**Prerequisites:** Rust (`rustup target add aarch64-linux-android`), Android SDK (API 36), NDK `27.1.12297006`, CMake `3.22.1`, JDK 17+.
```powershell
$ndkBin = "$env:ANDROID_HOME\ndk\27.1.12297006\toolchains\llvm\prebuilt\windows-x86_64\bin"
$env:CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER = "$ndkBin\aarch64-linux-android29-clang.cmd"
$env:CARGO_TARGET_AARCH64_LINUX_ANDROID_AR = "$ndkBin\llvm-ar.exe"

Push-Location third_party\tinyasr
cargo build --release --features c-api --target aarch64-linux-android
Pop-Location

New-Item -ItemType Directory -Force -Path app\src\main\jniLibs\arm64-v8a | Out-Null
Copy-Item third_party\tinyasr\target\aarch64-linux-android\release\libtinyasr.a app\src\main\jniLibs\arm64-v8a\libtinyasr.a -Force

.\gradlew.bat assembleRelease
```

### 3. Build Windows 11 App (`win-x64`)
**Prerequisites:** `.NET 10 SDK`, Rust (`rustup toolchain install stable-x86_64-pc-windows-gnu --profile minimal`).
```powershell
Push-Location windows\native-dll
cargo +stable-x86_64-pc-windows-gnu build --release --target x86_64-pc-windows-gnu
Pop-Location

dotnet publish windows\NanoScribe\NanoScribe.csproj -c Release -r win-x64 --self-contained false -o windows\publish
```

---

## Credits & License

- **NanoScribe** is licensed under the [Apache License 2.0](LICENSE).
- Powered by **[`dkaraush/tinyasr`](https://github.com/dkaraush/tinyasr)** by **Dmytro Karaush** (Apache-2.0) and **[Silero VAD](https://github.com/snakers4/silero-vad)** (MIT).
- Windows audio capture uses **[NAudio](https://github.com/naudio/NAudio)** (MIT).
