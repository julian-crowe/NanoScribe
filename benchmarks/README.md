# NanoScribe Offline Benchmark Suite

Reproducible, 100% offline benchmark tools for measuring **latency (Cold vs. Hot)** and **transcription accuracy (WER %)** across NanoScribe's three modes:

1. **`tinyasr`** — Baseline TinyASR (Enhanced AI OFF)
2. **`rules`** — Enhanced AI (Built-in Fast Rule Engine, `0 MB`)
3. **`gguf`** — Enhanced AI Plus (Local `.gguf` neural model via `llama.cpp`)

---

## Prerequisites

1. Run `.\scripts\setup-tinyasr.ps1` and build the Windows app once so `tinyasr.dll`, `llama.dll` + `ggml*.dll`, and `models/` are present in `windows\publish\`.
2. Prepare any English speech `.mp3` or `.wav` clip (and optionally an official `.txt` reference transcript for WER scoring).
3. *(Optional for `gguf` mode)* Download a local `.gguf` model such as `s1-mini-q4_k_m.gguf` (`"S1-mini" by "Superwhisper"`), `Gemma-3-1B-it`, or `Qwen3`.

---

## 1. Run Latency & Transcription Benchmark (Windows x64)

```powershell
# Build the benchmark runner and copy native runtime DLLs + bundled models
dotnet build benchmarks\WinBench\WinBench.csproj -c Release -o benchmarks\WinBench\out
Copy-Item windows\publish\*.dll benchmarks\WinBench\out\ -Force
Copy-Item windows\publish\models benchmarks\WinBench\out\models -Recurse -Force

# Run each mode in its own fresh cold OS process for apples-to-apples timings
.\benchmarks\WinBench\out\WinBench.exe --mode tinyasr --audio sample.mp3 --out raw.json
.\benchmarks\WinBench\out\WinBench.exe --mode rules   --audio sample.mp3 --out rules.json
.\benchmarks\WinBench\out\WinBench.exe --mode gguf    --audio sample.mp3 --gguf path\to\model.gguf --out plus.json
```

Optional flags:
- `--trim-seconds 30` — Trims leading silence and benchmarks only the first `N` seconds of speech (e.g., `30` or `60`).

---

## 2. Score Word Error Rate (WER %) & Word-Level Diff

Requires Python 3.8+ (standard library only):

```powershell
python benchmarks\score_wer.py --ref reference.txt --raw raw.json --enhanced plus.json
```

---

## 3. Regenerate the Benchmark Chart PNG

Requires Python 3.8+ with `Pillow` (`pip install pillow`):

```powershell
python benchmarks\make_chart.py --rules 0.05 --plus-hot 0.77 --plus-cold 1.24 --out docs\assets\benchmark.png
```
