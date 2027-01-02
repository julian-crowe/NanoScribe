<div align="center">

<img src="docs/assets/banner.png" width="720" alt="NanoScribe — 100% Offline AI Voice Dictation for Android & Windows 11" />

<br /><br />

**Fast, 100% offline AI voice dictation for Android and Windows 11.**
Runs completely locally on your device with **zero internet access**, powered by [Dmytro Karaush's `tinyasr`](https://github.com/dkaraush/tinyasr).

</div>

- **Zero Internet Access:** Android declares **no `INTERNET` permission** at all (enforced offline by the OS kernel); Windows makes zero network calls. Your voice never leaves your device.
- **Instant On-Device Speed & Upgraded English Engine:** Dedicated quantized INT4 English Zipformer2 (`en.tzf`, **~26% fewer errors** with built-in `.tpnc` punctuation/capitalization transformer, noise/echo rejection, and `AVX-512` / `AVX2` / `NEON` SIMD kernels)—streams while you speak and finishes in milliseconds.
- **75 Languages, Still 100% Offline:** Dedicated high-accuracy English (`en`) is built in out of the box. Import any other `.tzf.gz` language pack (Spanish, Italian, Portuguese, French, German, Japanese, and 70+ more) from your local files—no in-app downloader needed.
- **New - Live Scrolling Transcript Preview (Toggleable, ON by default):** Floating preview card above your dictation bar (both Android & Windows 11) showing live words as you speak—with subtle warm-gold highlights whenever spelling, capitalization, punctuation, or Enhanced AI corrections update on the fly, plus Hybrid Mode C background sentence polishing (`~6×` faster finish on long dictations).
- **New - Automatic Context Biasing & Offline Paragraphing (`TinyPar`):** Always-on local context biasing (active window/app title + up to 500 chars before the caret, skipping passwords) boosts spelling of names & jargon already on screen, while bundled `TinyPar` inserts natural offline paragraph breaks (`\n\n`) on multi-topic dictations.
- **Enhanced AI (Optional, 0 MB):** Instant on-device cleanup switch—removes verbal filler words (*um, uh, erm*), deduplicates stutters, formats spoken numbered lists, and adds a **Personal Dictionary** for custom names & jargon (`0 ms`, all 75 languages).
- **Enhanced AI Plus (Optional, ~460 MB `.gguf`):** Local AI neural rewrite powered by `llama.cpp`—resolves mid-sentence self-corrections (*"Wednesday—no, Thursday"*), adds smart punctuation & dialogue quotes, and fixes contextual transcription errors 100% offline.
- **Verifiable Cloud Builds:** Official release APKs and Windows ZIPs are compiled directly from this public source code by GitHub Actions with `SHA256SUMS.txt`.

> **Quick Download:** Regular users do **not** need to build from source or run any scripts—grab the latest `NanoScribe-Android-*.apk` or `NanoScribe-Windows-*.zip` from [**Releases**](../../releases).

---

## App Showcase

| Android | Windows 11 |
| :---: | :---: |
| https://github.com/user-attachments/assets/dad8a3c1-623c-4730-8626-200e9f40809d | https://github.com/user-attachments/assets/343aae59-f522-41d9-bc28-2baee6676b9b |

---

## Enhanced AI

TinyASR is remarkably fast and accurate at raw speech recognition, but like every pure acoustic model it transcribes *literally* everything you say—including verbal hesitations (*"um", "uh", "erm"*), accidental word stutters (*"I I think"*), mid-sentence mind changes (*"Let's meet Wednesday—actually no, Thursday"*), unformatted spoken lists, and occasional phonetically identical homophones.

Starting in **v2.0**, NanoScribe adds an **optional** two-tier **Enhanced AI Processing** pipeline (available on both Android and Windows 11, **off by default** so standard TinyASR stays untouched unless you flip the switch):

- **Enhanced AI (`0 MB`, `< 1 ms`):** Works immediately out of the box with zero extra downloads. Strips filler words, deduplicates accidental stutters, formats spoken numbered lists in multi-line boxes, and unlocks a **Personal Dictionary** that acoustically boosts custom names, brands, and technical jargon across all 75 languages at `0 ms` latency.
- **Enhanced AI Plus (`~460 MB` local `.gguf`):** For full smart dictation, download a compatible `.gguf` model in your browser—such as **`"S1-mini"` by `"Superwhisper"`** (`s1-mini-q4_k_m.gguf`), `Gemma-3-1B-it`, or `Qwen3`—and import it locally inside NanoScribe. Powered by embedded `llama.cpp` with pinned KV-prefix caching, Prompt Lookup Decoding, automatic sentence-boundary chunking, and 5-minute idle RAM unloading, it resolves mid-sentence self-corrections, adds smart punctuation/quotes, and fixes contextual errors—while staying **100% offline with zero `INTERNET` permission** and only a marginal sub-second to ~1.2s processing overhead on typical messages.

<div align="center">

<img src="docs/assets/benchmark.png" width="760" alt="NanoScribe Offline Post-Processing Benchmark — Baseline vs Enhanced AI vs Enhanced AI Plus" />

*Full 30s, 60s, and 3-minute Cold vs. Hot dataset and WER accuracy report: [**docs/BENCHMARKS.md**](docs/BENCHMARKS.md) • Reproducible scripts: [**benchmarks/**](benchmarks/)*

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

Dedicated high-accuracy English (`en`) is included by default. To add any of `tinyasr`'s **75 languages** (including Spanish, Italian, Portuguese, French, German, Japanese, and more) without granting NanoScribe internet access:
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
- Optional **Enhanced AI Plus** local GGUF inference powered by **[`ggml-org/llama.cpp`](https://github.com/ggml-org/llama.cpp)** (MIT) and compatible with **`"S1-mini"` by `"Superwhisper"`** (`s1-mini-GGUF`), `Gemma-3`, and `Qwen3`.
- Windows audio capture uses **[NAudio](https://github.com/naudio/NAudio)** (MIT).
