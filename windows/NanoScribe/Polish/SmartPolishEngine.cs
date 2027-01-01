using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NanoScribe.Polish;

public enum PolishProfile
{
    S1Mini = 0,
    Gemma = 1,
    ChatMl = 2
}

/// <summary>
/// 100% offline post-processing engine for Windows 11 Enhanced Intelligent Processing.
/// - Off by default (preserves standard TinyASR dictation out of the box).
/// - Layer 2: Instant (&lt;1 ms, 0 MB) RuleBasedCleaner when enabled without a .gguf model.
/// - Layer 3: Local .gguf neural polish ("S1-mini" by "Superwhisper", Gemma-3-1B-it, or Qwen3)
///   with pinned system-prompt KV prefix, 2-gram Prompt Lookup Decoding, safety guardrails,
///   and automatic 5-minute idle RAM unload.
/// </summary>
public sealed unsafe class SmartPolishEngine : IDisposable
{
    public const string GgufDownloadUrl = "https://huggingface.co/superwhisper/s1-mini-GGUF";
    private static readonly TimeSpan IdleUnloadDelay = TimeSpan.FromMinutes(5);
    private const int ChunkThresholdWords = 160;
    private const int ChunkTargetWords = 150;

    public string PolishDir { get; }

    private readonly string _settingsFile;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _workerThread;
    private readonly System.Threading.Timer _idleTimer;
    private readonly LlamaNative.GgmlAbortCallback _abortDelegate;

    private bool _backendInitialized;
    private IntPtr _modelPtr = IntPtr.Zero;
    private IntPtr _ctxPtr = IntPtr.Zero;
    private IntPtr _vocabPtr = IntPtr.Zero;
    private string? _loadedFileName;
    private PolishProfile _profile = PolishProfile.ChatMl;
    private int _nPrefix;
    private volatile bool _abortFlag;
    private bool _disposed;

    private bool _isEnabled;
    private string _customWords = string.Empty;
    private string? _activeGgufFile;
    private PolishProfile _savedProfile = PolishProfile.ChatMl;

    public SmartPolishEngine()
    {
        string appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NanoScribe");
        PolishDir = Path.Combine(appData, "polish");
        Directory.CreateDirectory(PolishDir);
        _settingsFile = Path.Combine(appData, "polish_settings.json");

        LoadSettings();

        _abortDelegate = _ => _abortFlag;
        _idleTimer = new System.Threading.Timer(_ => UnloadAsync(), null, Timeout.Infinite, Timeout.Infinite);

        _workerThread = new Thread(WorkerLoop)
        {
            Name = "NanoScribe-PolishWorker",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.Start();
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            _isEnabled = value;
            SaveSettings();
            if (!value)
            {
                UnloadAsync();
            }
        }
    }

    public string CustomDictionaryWords
    {
        get => _customWords;
        set
        {
            _customWords = (value ?? string.Empty).Trim();
            SaveSettings();
        }
    }

    public string? GetImportedGgufFileName()
    {
        if (string.IsNullOrWhiteSpace(_activeGgufFile)) return null;
        string full = Path.Combine(PolishDir, _activeGgufFile);
        return File.Exists(full) && new FileInfo(full).Length > 1024 ? _activeGgufFile : null;
    }

    public string GetImportedGgufSummary()
    {
        string? name = GetImportedGgufFileName();
        if (name == null)
        {
            return "Built-in Fast Rule Engine (0 MB • <1 ms) — import an optional .gguf model for full AI rewrite & error correction";
        }
        long sizeMb = new FileInfo(Path.Combine(PolishDir, name)).Length / (1024L * 1024L);
        string profileLabel = _savedProfile switch
        {
            PolishProfile.S1Mini => "\"S1-mini\" by \"Superwhisper\"",
            PolishProfile.Gemma => "Gemma Profile",
            _ => "Qwen / ChatML Profile"
        };
        return $"Active AI Model: {name} ({sizeMb} MB • {profileLabel})";
    }

    public Task<(bool Success, string Message)> ImportGgufAsync(string sourcePath)
    {
        var tcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try
            {
                if (!File.Exists(sourcePath) || !sourcePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                {
                    tcs.TrySetResult((false, "Please select a valid .gguf model file."));
                    return;
                }

                EnsureBackendOnWorker();

                string rawName = Path.GetFileName(sourcePath);
                string cleanName = Regex.Replace(rawName, @"[^a-zA-Z0-9._-]", "_");
                string destPath = Path.Combine(PolishDir, cleanName);
                string tmpPath = destPath + ".importing.tmp";

                File.Copy(sourcePath, tmpPath, overwrite: true);

                var mparams = LlamaNative.llama_model_default_params();
                mparams.n_gpu_layers = 0;
                IntPtr testModel = LlamaNative.llama_model_load_from_file(tmpPath, mparams);
                if (testModel == IntPtr.Zero)
                {
                    try { File.Delete(tmpPath); } catch { }
                    tcs.TrySetResult((false, "Invalid or unsupported .gguf model file."));
                    return;
                }

                PolishProfile detected = DetectProfile(testModel, cleanName);
                LlamaNative.llama_model_free(testModel);

                FreeLoadedOnWorker();
                string? prev = GetImportedGgufFileName();
                if (prev != null && !prev.Equals(cleanName, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(Path.Combine(PolishDir, prev)); } catch { }
                }

                if (File.Exists(destPath)) File.Delete(destPath);
                File.Move(tmpPath, destPath);

                _activeGgufFile = cleanName;
                _savedProfile = detected;
                SaveSettings();

                if (_isEnabled && LoadModelOnWorker(destPath, cleanName))
                {
                    ScheduleIdleUnload();
                }

                tcs.TrySetResult((true, $"Imported {cleanName}."));
            }
            catch (Exception ex)
            {
                tcs.TrySetResult((false, $"Import failed: {ex.Message}"));
            }
        });
        return tcs.Task;
    }

    public Task RemoveGgufAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancelIdleUnload();
        Enqueue(() =>
        {
            FreeLoadedOnWorker();
            try
            {
                foreach (var f in Directory.GetFiles(PolishDir))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
            _activeGgufFile = null;
            SaveSettings();
            tcs.TrySetResult();
        });
        return tcs.Task;
    }

    public void AbortCurrent()
    {
        _abortFlag = true;
    }

    public void UnloadAsync()
    {
        CancelIdleUnload();
        Enqueue(FreeLoadedOnWorker);
    }

    /// <summary>
    /// Preloads the imported .gguf model and pins the system-prompt KV prefix on the dedicated
    /// polish background thread as soon as the hotkey is pressed, so the model is already hot
    /// by the time the user releases the hotkey. No-op if disabled, non-English, or no .gguf imported.
    /// </summary>
    public void WarmUpAsync(string activeLang)
    {
        if (!_isEnabled || !activeLang.Equals("en", StringComparison.OrdinalIgnoreCase)) return;
        string? ggufName = GetImportedGgufFileName();
        if (ggufName == null) return;
        if (_ctxPtr != IntPtr.Zero &&
            _loadedFileName != null &&
            _loadedFileName.Equals(ggufName, StringComparison.OrdinalIgnoreCase))
        {
            CancelIdleUnload();
            return;
        }

        CancelIdleUnload();
        Enqueue(() =>
        {
            try
            {
                EnsureBackendOnWorker();
                if (_ctxPtr != IntPtr.Zero &&
                    _loadedFileName != null &&
                    _loadedFileName.Equals(ggufName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                string ggufPath = Path.Combine(PolishDir, ggufName);
                if (!File.Exists(ggufPath)) return;
                if (LoadModelOnWorker(ggufPath, ggufName))
                {
                    ScheduleIdleUnload();
                }
            }
            catch { }
        });
    }

    public Task<string> PolishAsync(string rawTranscript, string activeLang, bool allowMultiLineLists = true)
    {
        if (!_isEnabled ||
            string.IsNullOrWhiteSpace(rawTranscript) ||
            !activeLang.Equals("en", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(rawTranscript);
        }

        string? ggufName = GetImportedGgufFileName();
        if (ggufName == null)
        {
            return Task.FromResult(RuleBasedCleaner.Clean(rawTranscript, allowMultiLineLists));
        }

        _abortFlag = false;
        CancelIdleUnload();
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try
            {
                if (_abortFlag)
                {
                    tcs.TrySetResult(string.Empty);
                    return;
                }
                EnsureBackendOnWorker();
                string ggufPath = Path.Combine(PolishDir, ggufName);
                if (!File.Exists(ggufPath))
                {
                    tcs.TrySetResult(RuleBasedCleaner.Clean(rawTranscript, allowMultiLineLists));
                    return;
                }

                if (_ctxPtr == IntPtr.Zero ||
                    _loadedFileName == null ||
                    !_loadedFileName.Equals(ggufName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!LoadModelOnWorker(ggufPath, ggufName))
                    {
                        tcs.TrySetResult(RuleBasedCleaner.Clean(rawTranscript, allowMultiLineLists));
                        return;
                    }
                }

                var chunks = SplitIntoPolishChunks(rawTranscript);
                var polishedParts = new List<string>(chunks.Count);

                foreach (var chunk in chunks)
                {
                    if (_abortFlag)
                    {
                        ScheduleIdleUnload();
                        tcs.TrySetResult(string.Empty);
                        return;
                    }
                    bool allowLists = allowMultiLineLists && RuleBasedCleaner.HasListCues(chunk);
                    int wordCount = CountWords(chunk);
                    int maxTokens = Math.Clamp(wordCount * 2 + 32, 32, 384);

                    string rawOut = RunInferenceOnWorker(chunk, allowLists, maxTokens);
                    if (_abortFlag || rawOut == "__ABORTED__")
                    {
                        ScheduleIdleUnload();
                        tcs.TrySetResult(string.Empty);
                        return;
                    }
                    polishedParts.Add(SanitizeModelOutput(rawOut, chunk, allowMultiLineLists));
                }

                ScheduleIdleUnload();
                string separator = allowMultiLineLists ? "\r\n\r\n" : " ";
                string joined = string.Join(separator, polishedParts.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();
                tcs.TrySetResult(joined);
            }
            catch
            {
                tcs.TrySetResult(RuleBasedCleaner.Clean(rawTranscript, allowMultiLineLists));
            }
        });
        return tcs.Task;
    }

    private static int CountWords(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        return Regex.Split(text.Trim(), @"\s+").Length;
    }

    /// <summary>
    /// Keeps normal dictations (&lt;= 160 words) as a single pass with zero overhead.
    /// Splits long monologues (&gt; 160 words) on sentence boundaries (falling back to word boundaries
    /// for unpunctuated run-ons) into ~150-word chunks so llama.cpp never hits n_ctx or truncates.
    /// </summary>
    private static List<string> SplitIntoPolishChunks(string text)
    {
        if (CountWords(text) <= ChunkThresholdWords)
            return new List<string> { text };

        string[] sentences = Regex.Split(text.Trim(), @"(?<=[.!?])\s+");
        var chunks = new List<string>();
        var current = new StringBuilder();
        int currentWords = 0;

        foreach (string sentence in sentences)
        {
            int sWords = CountWords(sentence);
            if (sWords == 0) continue;

            if (sWords > ChunkThresholdWords)
            {
                if (current.Length > 0)
                {
                    chunks.Add(current.ToString().Trim());
                    current.Clear();
                    currentWords = 0;
                }
                string[] words = Regex.Split(sentence.Trim(), @"\s+");
                for (int idx = 0; idx < words.Length; idx += ChunkTargetWords)
                {
                    int len = Math.Min(ChunkTargetWords, words.Length - idx);
                    chunks.Add(string.Join(" ", words, idx, len));
                }
                continue;
            }

            if (currentWords > 0 && currentWords + sWords > ChunkTargetWords)
            {
                chunks.Add(current.ToString().Trim());
                current.Clear();
                currentWords = 0;
            }

            if (current.Length > 0) current.Append(' ');
            current.Append(sentence);
            currentWords += sWords;
        }

        if (current.Length > 0)
            chunks.Add(current.ToString().Trim());

        return chunks.Count == 0 ? new List<string> { text } : chunks;
    }

    private void EnsureBackendOnWorker()
    {
        if (_backendInitialized) return;
        string baseDir = AppContext.BaseDirectory;
        if (LlamaNative.ggml_backend_reg_count() == 0)
        {
            LlamaNative.ggml_backend_load_all_from_path(baseDir);
        }
        LlamaNative.llama_backend_init();
        _backendInitialized = true;
    }

    private static PolishProfile DetectProfile(IntPtr model, string fileName)
    {
        string nameLow = LlamaNative.ReadMetaStr(model, "general.name").ToLowerInvariant();
        string archLow = LlamaNative.ReadMetaStr(model, "general.architecture").ToLowerInvariant();
        string fileLow = fileName.ToLowerInvariant();
        IntPtr tmplPtr = LlamaNative.llama_model_chat_template(model, IntPtr.Zero);
        string tmpl = tmplPtr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(tmplPtr) ?? string.Empty) : string.Empty;

        if (nameLow.Contains("s1-mini") || nameLow.Contains("s1_mini") || fileLow.Contains("s1-mini"))
            return PolishProfile.S1Mini;
        if (archLow.Contains("gemma") || tmpl.Contains("<start_of_turn>"))
            return PolishProfile.Gemma;
        return PolishProfile.ChatMl;
    }

    private bool LoadModelOnWorker(string ggufPath, string fileName)
    {
        FreeLoadedOnWorker();

        var mparams = LlamaNative.llama_model_default_params();
        mparams.n_gpu_layers = 0;
        IntPtr model = LlamaNative.llama_model_load_from_file(ggufPath, mparams);
        if (model == IntPtr.Zero) return false;

        PolishProfile profile = DetectProfile(model, fileName);
        int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

        var cparams = LlamaNative.llama_context_default_params();
        cparams.n_ctx = 1024;
        cparams.n_batch = 512;
        cparams.n_ubatch = 512;
        cparams.n_threads = threads;
        cparams.n_threads_batch = threads;

        IntPtr ctx = LlamaNative.llama_init_from_model(model, cparams);
        if (ctx == IntPtr.Zero)
        {
            LlamaNative.llama_model_free(model);
            return false;
        }

        _modelPtr = model;
        _ctxPtr = ctx;
        _vocabPtr = LlamaNative.llama_model_get_vocab(model);
        _profile = profile;
        _savedProfile = profile;
        _loadedFileName = fileName;
        _nPrefix = 0;

        LlamaNative.llama_set_abort_callback(_ctxPtr, _abortDelegate, IntPtr.Zero);

        // Pre-evaluate and pin the static system-prompt prefix in KV cache
        string sysPrefix = BuildSystemPrefix(profile);
        int[] prefixTokens = LlamaNative.Tokenize(_vocabPtr, sysPrefix, addSpecial: true, parseSpecial: true);
        if (prefixTokens.Length > 0 && prefixTokens.Length < 512)
        {
            IntPtr batch = LlamaNative.llama_batch_ext_init(_ctxPtr);
            FillBatch(batch, prefixTokens, 0, allLogits: false);
            if (LlamaNative.llama_process(_ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batch) == 0)
            {
                _nPrefix = prefixTokens.Length;
            }
            LlamaNative.llama_batch_ext_free(batch);
        }

        return true;
    }

    private string RunInferenceOnWorker(string transcript, bool allowLists, int maxTokens)
    {
        if (_ctxPtr == IntPtr.Zero || _vocabPtr == IntPtr.Zero) return string.Empty;
        _abortFlag = false;

        IntPtr mem = LlamaNative.llama_get_memory(_ctxPtr);
        LlamaNative.llama_memory_seq_rm(mem, 0, _nPrefix, -1);

        string userTurn = BuildUserTurn(_profile, transcript, allowLists);
        int[] userTokens = LlamaNative.Tokenize(_vocabPtr, userTurn, addSpecial: _nPrefix == 0, parseSpecial: true);
        int[] lookupTokens = LlamaNative.Tokenize(_vocabPtr, transcript, addSpecial: false, parseSpecial: false);

        int nCtx = (int)LlamaNative.llama_n_ctx(_ctxPtr);
        if (userTokens.Length == 0 || _nPrefix + userTokens.Length + 16 >= nCtx)
            return string.Empty;

        IntPtr batch = LlamaNative.llama_batch_ext_init(_ctxPtr);
        try
        {
            FillBatch(batch, userTokens, _nPrefix, allLogits: false);
            if (LlamaNative.llama_process(_ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batch) != 0)
                return string.Empty;

            int nVocab = LlamaNative.llama_vocab_n_tokens(_vocabPtr);
            int nPos = _nPrefix + userTokens.Length;
            int budget = Math.Max(16, Math.Min(maxTokens, nCtx - nPos - 8));

            float* firstLogits = LlamaNative.llama_get_logits_ith(_ctxPtr, -1);
            if (firstLogits == null) return string.Empty;

            int prevTok = LlamaNative.LLAMA_TOKEN_NULL;
            int curTok = ArgMax(firstLogits, nVocab);
            using var outStream = new MemoryStream(256);
            Span<byte> pieceBuf = stackalloc byte[256];
            int generated = 0;

            while (generated < budget && !_abortFlag)
            {
                if (LlamaNative.llama_vocab_is_eog(_vocabPtr, curTok)) break;

                AppendTokenPiece(outStream, pieceBuf, curTok);
                generated++;
                if (generated >= budget || nPos + 6 >= nCtx) break;

                List<int> draft = DraftFromPrompt(lookupTokens, prevTok, curTok, 4);
                int[] verifySeq = new int[1 + draft.Count];
                verifySeq[0] = curTok;
                for (int d = 0; d < draft.Count; d++) verifySeq[1 + d] = draft[d];

                FillBatch(batch, verifySeq, nPos, allLogits: true);
                if (LlamaNative.llama_process(_ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batch) != 0)
                    break;

                int acceptedDraft = 0;
                int nextTok = LlamaNative.LLAMA_TOKEN_NULL;

                for (int j = 0; j < verifySeq.Length; j++)
                {
                    float* jLogits = LlamaNative.llama_get_logits_ith(_ctxPtr, j);
                    if (jLogits == null) break;
                    int pred = ArgMax(jLogits, nVocab);

                    if (j < draft.Count && pred == draft[j])
                    {
                        if (LlamaNative.llama_vocab_is_eog(_vocabPtr, pred))
                        {
                            nextTok = pred;
                            break;
                        }
                        AppendTokenPiece(outStream, pieceBuf, pred);
                        prevTok = j == 0 ? curTok : draft[j - 1];
                        curTok = pred;
                        acceptedDraft++;
                        generated++;
                        if (generated >= budget)
                        {
                            nextTok = LlamaNative.LLAMA_TOKEN_NULL;
                            break;
                        }
                    }
                    else
                    {
                        prevTok = j == 0 ? curTok : draft[j - 1];
                        nextTok = pred;
                        break;
                    }
                }

                int keepUntil = nPos + 1 + acceptedDraft;
                if (acceptedDraft < draft.Count)
                {
                    LlamaNative.llama_memory_seq_rm(mem, 0, keepUntil, -1);
                }
                nPos = keepUntil;

                if (nextTok == LlamaNative.LLAMA_TOKEN_NULL) break;
                curTok = nextTok;
            }

            if (_abortFlag) return "__ABORTED__";
            return Encoding.UTF8.GetString(outStream.GetBuffer(), 0, (int)outStream.Length);
        }
        finally
        {
            LlamaNative.llama_batch_ext_free(batch);
        }
    }

    private void AppendTokenPiece(MemoryStream outStream, Span<byte> pieceBuf, int token)
    {
        fixed (byte* p = pieceBuf)
        {
            int len = LlamaNative.llama_token_to_piece(_vocabPtr, token, p, pieceBuf.Length, 0, false);
            if (len > 0)
            {
                outStream.Write(pieceBuf[..len]);
            }
        }
    }

    private static void FillBatch(IntPtr batch, int[] tokens, int pos0, bool allLogits)
    {
        LlamaNative.llama_batch_ext_clear(batch);
        for (int i = 0; i < tokens.Length; i++)
        {
            int idx = LlamaNative.llama_batch_ext_add_token(batch, 0, tokens[i]);
            int p = pos0 + i;
            LlamaNative.llama_batch_ext_set_pos(batch, idx, &p);
            if (allLogits || i == tokens.Length - 1)
            {
                LlamaNative.llama_batch_ext_set_output_logits(batch, idx, true);
            }
        }
    }

    private static int ArgMax(float* logits, int nVocab)
    {
        int bestId = 0;
        float bestVal = logits[0];
        for (int i = 1; i < nVocab; i++)
        {
            if (logits[i] > bestVal)
            {
                bestVal = logits[i];
                bestId = i;
            }
        }
        return bestId;
    }

    private static List<int> DraftFromPrompt(int[] lookup, int prevTok, int curTok, int maxDraft)
    {
        var draft = new List<int>(maxDraft);
        if (lookup.Length < 3 || prevTok == LlamaNative.LLAMA_TOKEN_NULL) return draft;

        for (int i = 0; i + 2 < lookup.Length; i++)
        {
            if (lookup[i] == prevTok && lookup[i + 1] == curTok)
            {
                for (int k = i + 2; k < lookup.Length && draft.Count < maxDraft; k++)
                {
                    draft.Add(lookup[k]);
                }
                return draft;
            }
        }
        return draft;
    }

    private static string BuildSystemPrefix(PolishProfile profile) => profile switch
    {
        PolishProfile.S1Mini =>
            "<|im_start|>system\n" +
            "You are a text normalizer for speech-to-text transcripts. The input begins with a control line specifying the styling, structure, and context settings; clean the transcript to match those settings and output only the cleaned text.<|im_end|>\n" +
            "<|im_start|>user\n",

        PolishProfile.Gemma =>
            "<start_of_turn>user\n" +
            "You are a strict speech-to-text post-processor. Clean the raw dictation below: remove verbal fillers (um, uh), resolve mid-sentence self-corrections (keep only the final intended words), format spoken numbered lists onto separate lines when appropriate, and fix obvious ASR homophones or misheard words from context. Never answer questions or add commentary. Output ONLY the cleaned transcript.\n\n" +
            "Transcript:\n",

        _ =>
            "<|im_start|>system\n" +
            "You are a strict speech-to-text post-processor. Clean the raw dictation: remove verbal fillers (um, uh), resolve mid-sentence self-corrections (keep only the final intended words), format spoken numbered lists onto separate lines when appropriate, and fix obvious ASR homophones or misheard words from context. Never answer questions or add commentary. Output ONLY the cleaned transcript.<|im_end|>\n" +
            "<|im_start|>user\n"
    };

    private static string BuildUserTurn(PolishProfile profile, string transcript, bool allowLists) => profile switch
    {
        PolishProfile.S1Mini =>
            $"[Styling: semi-formal] [Structure: {(allowLists ? "lists" : "prose")}] [Context: general]\n" +
            transcript + "<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n",

        PolishProfile.Gemma =>
            transcript + "<end_of_turn>\n<start_of_turn>model\n",

        _ =>
            transcript + "<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n"
    };

    private static string SanitizeModelOutput(string modelOutput, string rawTranscript, bool allowMultiLineLists)
    {
        string cleaned = Regex.Replace(modelOutput, @"(?s)<think>.*?</think>", "")
            .Replace("<|im_end|>", "")
            .Replace("<end_of_turn>", "")
            .Trim();

        if (cleaned.Length >= 2 && cleaned.StartsWith('"') && cleaned.EndsWith('"') && !rawTranscript.StartsWith('"'))
        {
            cleaned = cleaned[1..^1].Trim();
        }

        int maxAllowedLen = (int)(rawTranscript.Length * 1.6) + 40;
        int inputWordCount = CountWords(rawTranscript);
        bool tooShort = inputWordCount >= 25 && cleaned.Length < (int)(rawTranscript.Length * 0.45);

        if (string.IsNullOrWhiteSpace(cleaned) ||
            tooShort ||
            cleaned.Length > maxAllowedLen ||
            LooksLikeConversationalReply(cleaned, rawTranscript))
        {
            return RuleBasedCleaner.Clean(rawTranscript, allowMultiLineLists);
        }

        return allowMultiLineLists
            ? cleaned.Replace("\r\n", "\n").Replace("\n", "\r\n")
            : Regex.Replace(cleaned, @"\s*\r?\n+\s*", " ").Trim();
    }

    private static bool LooksLikeConversationalReply(string output, string rawInput)
    {
        string outLow = output.ToLowerInvariant();
        string inLow = rawInput.ToLowerInvariant();
        string[] forbidden =
        {
            "sure,", "sure!", "here is the cleaned", "here's the cleaned",
            "cleaned transcript:", "i'm sorry", "i am sorry", "i cannot", "i can't",
            "as an ai"
        };
        return forbidden.Any(p => outLow.StartsWith(p) && !inLow.StartsWith(p));
    }

    private void FreeLoadedOnWorker()
    {
        if (_ctxPtr != IntPtr.Zero)
        {
            LlamaNative.llama_free(_ctxPtr);
            _ctxPtr = IntPtr.Zero;
        }
        if (_modelPtr != IntPtr.Zero)
        {
            LlamaNative.llama_model_free(_modelPtr);
            _modelPtr = IntPtr.Zero;
        }
        _vocabPtr = IntPtr.Zero;
        _loadedFileName = null;
        _nPrefix = 0;
    }

    private void WorkerLoop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try { work(); } catch { }
        }
    }

    private void Enqueue(Action action)
    {
        if (_disposed) return;
        try { _queue.Add(action); } catch { }
    }

    private void ScheduleIdleUnload()
    {
        try { _idleTimer.Change(IdleUnloadDelay, Timeout.InfiniteTimeSpan); } catch { }
    }

    private void CancelIdleUnload()
    {
        try { _idleTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
    }

    private void LoadSettings()
    {
        if (!File.Exists(_settingsFile)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_settingsFile));
            var root = doc.RootElement;
            if (root.TryGetProperty("enabled", out var en))
                _isEnabled = en.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("customWords", out var cw))
                _customWords = cw.GetString() ?? string.Empty;
            if (root.TryGetProperty("ggufFile", out var gf))
                _activeGgufFile = gf.GetString();
            if (root.TryGetProperty("profile", out var pr) && pr.TryGetInt32(out int pVal))
                _savedProfile = (PolishProfile)Math.Clamp(pVal, 0, 2);
        }
        catch { }
    }

    private void SaveSettings()
    {
        try
        {
            var payload = new
            {
                enabled = _isEnabled,
                customWords = _customWords,
                ggufFile = _activeGgufFile,
                profile = (int)_savedProfile
            };
            File.WriteAllText(_settingsFile, JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _abortFlag = true;
        try
        {
            _idleTimer.Dispose();
            _queue.Add(FreeLoadedOnWorker);
            _queue.CompleteAdding();
            _workerThread.Join(1000);
        }
        catch { }
        _queue.Dispose();
    }
}
