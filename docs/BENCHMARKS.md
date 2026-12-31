# NanoScribe Offline Benchmarks

All benchmarks below were executed **100% offline** using the exact same decoded 16 kHz mono float32 PCM audio from Terry Moore's TED talk (*"How to tie your shoes"*, 2m 59s / 414 reference words) and `s1-mini-q4_k_m.gguf` (`461 MB`, Q4_K_M) via `llama.cpp` `b13852`.

---

## Mode Definitions

| Mode | Extra Download | What It Does |
| :--- | :---: | :--- |
| **Baseline (TinyASR)** | `0 MB` | Raw on-device speech-to-text (`beam=4`, default). |
| **Enhanced AI** | `0 MB` | Built-in deterministic rules (filler removal, stutter dedup, 1/2/3 spoken lists) + 0 ms acoustic Personal Dictionary. |
| **Enhanced AI Plus** | `~461 MB` | Optional local `.gguf` neural model (`"S1-mini" by "Superwhisper"`) for mid-sentence self-corrections, smart punctuation/quotes, and contextual homophone fixes. Auto-unloads after 5 minutes idle. |

---

## 1. Added Post-Submit Processing Time (Windows 11 x64 — Cold vs. Hot)

In live dictation, TinyASR streams audio while you speak (~50–100 ms finish on hotkey release). The table below measures the **additional post-processing time** added after TinyASR finishes, comparing **Cold Start** (first dictation after 5+ minutes idle, including model load & KV-prefix prefill) vs. **Hot** (subsequent dictations within 5 minutes while warm in RAM):

| Clip Length | Spoken Words | Baseline (TinyASR) | Enhanced AI (0 MB) | Enhanced AI Plus (Hot • <5 min) | Enhanced AI Plus (Cold Start) |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **30-Second Message** | 42 words | `0.00 s` | `+0.05 s` | **`+0.77 s`** *(37% faster)* | `+1.24 s` |
| **60-Second Paragraph** | 141 words | `0.00 s` | `+0.04 s` | `~+2.4 s` | `+2.95 s` |
| **3-Minute Monologue** | 410 words | `0.00 s` | `+0.03 s` | **`+6.47 s`** | `+6.94 s` |

---

## 2. Full Cold-Start End-to-End Dataset (Independent Fresh OS Processes, Windows 11 x64)

Each row was executed in a fresh, cold process (`TinyASR Load + Stream 100% Audio + Finish + Polish`):

| Clip Length | Mode | TinyASR Load | TinyASR Stream + Finish | Added Polish Time | Total Cold End-to-End | Output Words |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: |
| **30s** (`30.00 s`) | Baseline (TinyASR) | `283 ms` | `7,522 ms` | `0 ms` | `7,875 ms` | 42 |
| **30s** (`30.00 s`) | Enhanced AI (0 MB) | `270 ms` | `7,376 ms` | `54 ms` | `7,747 ms` | 42 |
| **30s** (`30.00 s`) | Enhanced AI Plus (Cold) | `276 ms` | `7,765 ms` | `1,474 ms` | `9,643 ms` | 42 |
| **60s** (`60.00 s`) | Baseline (TinyASR) | `269 ms` | `18,869 ms` | `0 ms` | `19,252 ms` | 141 |
| **60s** (`60.00 s`) | Enhanced AI (0 MB) | `259 ms` | `19,134 ms` | `35 ms` | `19,488 ms` | 141 |
| **60s** (`60.00 s`) | Enhanced AI Plus (Cold) | `144 ms` | `9,190 ms` | `2,948 ms` | `12,319 ms` | 141 |
| **3m** (`179.10 s`) | Baseline (TinyASR) | `126 ms` | `27,398 ms` | `0 ms` | `27,563 ms` | 410 |
| **3m** (`179.10 s`) | Enhanced AI (0 MB) | `126 ms` | `27,472 ms` | `34 ms` | `27,668 ms` | 410 |
| **3m** (`179.10 s`) | Enhanced AI Plus (Cold) | `127 ms` | `27,281 ms` | `7,072 ms` | `34,515 ms` | 408 |

---

## 3. Transcription Accuracy (WER vs. Official 414-Word TED Transcript)

| Mode | Word Error Rate (WER) | Word Accuracy | Substitutions | Deletions | Insertions |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **Baseline (TinyASR)** | `5.31%` | `94.69%` | 16 | 5 | 1 |
| **Enhanced AI Plus (`s1-mini`)** | `5.56%` | `94.44%` | 17 | 5 | 1 |

### Notable Edits Made by Enhanced AI Plus Across the 410-Word Talk
- Added Oxford comma (`worldly` → `worldly,`), clause commas (`by age 50,`, `around the loop,`), and proper dialogue quotation marks (`"Oh, your tying him wrong."`).
- Fixed contextual ASR mishearing (`strong form of the shoot.` → `strong form of the shoe.`).
- Zero hallucinations, zero dropped sentences, and zero truncation across the full 3-minute talk.
