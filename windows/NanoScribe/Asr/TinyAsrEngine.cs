using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace NanoScribe.Asr;

/// <summary>
/// Thread-safe wrapper around tinyasr.dll.
/// Runs all native calls on a single dedicated high-priority worker thread,
/// supports bundled + user-imported offline .tzf/.tzf.gz language packs,
/// streams audio while holding the hotkey, and runs full-context beam=4 decoding on release.
/// </summary>
public sealed class TinyAsrEngine : IDisposable
{
    private const uint BeamWidth = 4;

    public ModelPackManager PackManager { get; } = new();

    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _workerThread;
    private readonly List<(string Text, bool Join)> _committedWords = new();
    private int _commitSentenceCount;
    private string _lastPartialText = string.Empty;

    public event Action<int, string>? CommitSentenceReceived;
    public event Action<string, string>? LiveUpdateReceived;

    private IntPtr _modelsPtr = IntPtr.Zero;
    private string? _loadedModelFile;
    private IntPtr _sessionPtr = IntPtr.Zero;
    private bool _disposed;

    public bool IsReady { get; private set; }
    public string? LastError { get; private set; }

    public TinyAsrEngine()
    {
        _workerThread = new Thread(WorkerLoop)
        {
            Name = "TinyAsr-Worker",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.Start();
    }

    private void WorkerLoop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }
    }

    public Task<bool> InitializeAsync()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            bool ok = EnsureLoadedOnWorker();
            tcs.TrySetResult(ok);
        });
        return tcs.Task;
    }

    public Task<bool> SwitchLanguageAsync(string packFileName, string langCode)
    {
        PackManager.SetActiveSelection(packFileName, langCode);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            bool ok = EnsureLoadedOnWorker();
            tcs.TrySetResult(ok);
        });
        return tcs.Task;
    }

    public Task<(bool Success, string Message)> ImportPackAsync(string sourcePath)
    {
        var tcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try
            {
                PackManager.EnsureBundledModelsExtracted();
                string stagedPath = PackManager.StagePackFromFile(sourcePath);
                string vadPath = PackManager.GetVadPath();

                var err = new byte[512];
                IntPtr testPtr = TinyAsrNative.tinyasr_load_file(stagedPath, vadPath, err, (nuint)err.Length);
                if (testPtr == IntPtr.Zero)
                {
                    try { File.Delete(stagedPath); } catch { }
                    string reason = TinyAsrNative.ErrToString(err);
                    tcs.TrySetResult((false, $"Invalid tinyasr model: {(string.IsNullOrWhiteSpace(reason) ? "unsupported file" : reason)}"));
                    return;
                }

                var langs = ReadModelLangs(testPtr);
                TinyAsrNative.tinyasr_free(testPtr);

                if (langs.Count == 0)
                {
                    try { File.Delete(stagedPath); } catch { }
                    tcs.TrySetResult((false, "Model contains no recognizable languages."));
                    return;
                }

                string fileName = Path.GetFileName(stagedPath);
                PackManager.RegisterPack(fileName, langs);
                PackManager.SetActiveSelection(fileName, langs[0]);
                EnsureLoadedOnWorker();

                tcs.TrySetResult((true, $"Imported {fileName} ({string.Join(", ", langs)})"));
            }
            catch (Exception ex)
            {
                tcs.TrySetResult((false, $"Import failed: {ex.Message}"));
            }
        });
        return tcs.Task;
    }

    public Task<bool> RemovePackAsync(string packFileName)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            if (_loadedModelFile != null &&
                _loadedModelFile.Equals(packFileName, StringComparison.OrdinalIgnoreCase) &&
                _modelsPtr != IntPtr.Zero &&
                _sessionPtr == IntPtr.Zero)
            {
                TinyAsrNative.tinyasr_free(_modelsPtr);
                _modelsPtr = IntPtr.Zero;
                _loadedModelFile = null;
            }
            bool removed = PackManager.RemovePack(packFileName);
            if (removed) EnsureLoadedOnWorker();
            tcs.TrySetResult(removed);
        });
        return tcs.Task;
    }

    public Task<bool> StartSessionAsync(string? customWords = null, string? contextTitle = null, string? contextBeforeCaret = null)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            if (!EnsureLoadedOnWorker())
            {
                tcs.TrySetResult(false);
                return;
            }

            if (_sessionPtr != IntPtr.Zero)
            {
                TinyAsrNative.tinyasr_session_free(_sessionPtr);
                _sessionPtr = IntPtr.Zero;
            }

            _committedWords.Clear();
            _commitSentenceCount = 0;
            _lastPartialText = string.Empty;
            var (_, activeLang) = PackManager.GetActiveSelection();
            var err = new byte[512];
            _sessionPtr = TinyAsrNative.tinyasr_session_new(
                _modelsPtr, activeLang, IntPtr.Zero, BeamWidth, 0, err, (nuint)err.Length);

            if (_sessionPtr == IntPtr.Zero)
            {
                LastError = $"tinyasr_session_new failed: {TinyAsrNative.ErrToString(err)}";
                tcs.TrySetResult(false);
                return;
            }

            string? titleArg = string.IsNullOrWhiteSpace(contextTitle) ? null : contextTitle;
            string? descArg = string.IsNullOrWhiteSpace(contextBeforeCaret) ? null : contextBeforeCaret;
            string? capArg = string.IsNullOrWhiteSpace(customWords) ? null : customWords;
            if (titleArg != null || descArg != null || capArg != null)
            {
                TinyAsrNative.tinyasr_session_set_context(_sessionPtr, titleArg, descArg, capArg, 1.3f);
            }
            tcs.TrySetResult(true);
        });
        return tcs.Task;
    }

    public void PushAudioAsync(float[] pcm, int count)
    {
        if (count <= 0 || _disposed) return;
        Enqueue(() =>
        {
            if (_sessionPtr == IntPtr.Zero) return;
            IntPtr jsonPtr = TinyAsrNative.tinyasr_session_push(_sessionPtr, pcm, (nuint)count);
            ParseEvents(TinyAsrNative.PtrToUtf8(jsonPtr));
        });
    }

    public Task<string> FinishSessionAsync()
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            if (_sessionPtr == IntPtr.Zero)
            {
                tcs.TrySetResult(string.Empty);
                return;
            }

            IntPtr jsonPtr = TinyAsrNative.tinyasr_session_finish(_sessionPtr);
            ParseEvents(TinyAsrNative.PtrToUtf8(jsonPtr));

            TinyAsrNative.tinyasr_session_free(_sessionPtr);
            _sessionPtr = IntPtr.Zero;

            tcs.TrySetResult(BuildFinalText());
        });
        return tcs.Task;
    }

    public void CancelSessionAsync()
    {
        Enqueue(() =>
        {
            if (_sessionPtr != IntPtr.Zero)
            {
                TinyAsrNative.tinyasr_session_free(_sessionPtr);
                _sessionPtr = IntPtr.Zero;
            }
            _committedWords.Clear();
        });
    }

    private bool EnsureLoadedOnWorker()
    {
        try
        {
            PackManager.EnsureBundledModelsExtracted();
            var (targetPack, _) = PackManager.GetActiveSelection();

            if (_modelsPtr != IntPtr.Zero &&
                _loadedModelFile != null &&
                _loadedModelFile.Equals(targetPack, StringComparison.OrdinalIgnoreCase))
            {
                IsReady = true;
                return true;
            }

            if (_modelsPtr != IntPtr.Zero)
            {
                TinyAsrNative.tinyasr_free(_modelsPtr);
                _modelsPtr = IntPtr.Zero;
                _loadedModelFile = null;
            }

            string asrPath = Path.Combine(PackManager.ModelsDir, targetPack);
            string vadPath = PackManager.GetVadPath();
            var err = new byte[512];
            _modelsPtr = TinyAsrNative.tinyasr_load_file(asrPath, vadPath, err, (nuint)err.Length);
            if (_modelsPtr == IntPtr.Zero)
            {
                LastError = $"tinyasr_load_file failed: {TinyAsrNative.ErrToString(err)}";
                IsReady = false;
                return false;
            }

            // Use up to 6 threads (ideal for modern multi-core desktop CPUs)
            uint threads = (uint)Math.Clamp(Environment.ProcessorCount / 3, 2, 6);
            TinyAsrNative.tinyasr_set_threads(_modelsPtr, threads);

            // Load optional tinypar paragraph/line-break model when available
            string paraPath = PackManager.GetParaPath();
            if (File.Exists(paraPath) && new FileInfo(paraPath).Length > 1024)
            {
                var paraErr = new byte[512];
                TinyAsrNative.tinyasr_set_para_file(_modelsPtr, paraPath, paraErr, (nuint)paraErr.Length);
            }

            _loadedModelFile = targetPack;
            var langs = ReadModelLangs(_modelsPtr);
            if (langs.Count > 0)
            {
                PackManager.RegisterPack(targetPack, langs);
            }

            IsReady = true;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            IsReady = false;
            return false;
        }
    }

    private static List<string> ReadModelLangs(IntPtr modelsPtr)
    {
        var list = new List<string>();
        uint count = TinyAsrNative.tinyasr_lang_count(modelsPtr);
        for (uint i = 0; i < count; i++)
        {
            IntPtr ptr = TinyAsrNative.tinyasr_lang(modelsPtr, i);
            string? code = ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) : null;
            if (!string.IsNullOrWhiteSpace(code))
            {
                list.Add(code);
            }
        }
        return list;
    }

    private void Enqueue(Action action)
    {
        if (_disposed) return;
        try { _queue.Add(action); } catch { /* shutting down */ }
    }

    private void ParseEvents(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]") return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

            bool dirty = false;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var typeProp)) continue;
                string? type = typeProp.GetString();

                if (type == "commit")
                {
                    if (!item.TryGetProperty("words", out var wordsEl) || wordsEl.ValueKind != JsonValueKind.Array)
                        continue;

                    var chunk = new List<(string Text, bool Join)>();
                    foreach (var w in wordsEl.EnumerateArray())
                    {
                        string text = w.TryGetProperty("text", out var t) ? (t.GetString() ?? "") : "";
                        bool join = w.TryGetProperty("join", out var j) && j.ValueKind == JsonValueKind.True;
                        if (!string.IsNullOrEmpty(text))
                        {
                            _committedWords.Add((text, join));
                            chunk.Add((text, join));
                        }
                    }

                    if (chunk.Count > 0)
                    {
                        string chunkText = JoinTokens(chunk);
                        int idx = _commitSentenceCount++;
                        _lastPartialText = string.Empty;
                        dirty = true;
                        if (!string.IsNullOrEmpty(chunkText))
                        {
                            CommitSentenceReceived?.Invoke(idx, chunkText);
                        }
                    }
                }
                else if (type == "partial")
                {
                    var tokens = new List<(string Text, bool Join)>();
                    AppendWordArray(item, "open", tokens);
                    AppendWordArray(item, "tail", tokens);
                    string combined = JoinTokens(tokens);
                    if (combined != _lastPartialText)
                    {
                        _lastPartialText = combined;
                        dirty = true;
                    }
                }
                else if (type == "replace")
                {
                    _committedWords.Clear();
                    AppendWordArray(item, "words", _committedWords);
                    _lastPartialText = string.Empty;
                    dirty = true;
                }
            }

            if (dirty && LiveUpdateReceived != null)
            {
                LiveUpdateReceived.Invoke(JoinTokens(_committedWords), _lastPartialText);
            }
        }
        catch { }
    }

    private static void AppendWordArray(JsonElement item, string propName, List<(string Text, bool Join)> target)
    {
        if (!item.TryGetProperty(propName, out var wordsEl) || wordsEl.ValueKind != JsonValueKind.Array)
            return;
        foreach (var w in wordsEl.EnumerateArray())
        {
            string text = w.TryGetProperty("text", out var t) ? (t.GetString() ?? "") : "";
            bool join = w.TryGetProperty("join", out var j) && j.ValueKind == JsonValueKind.True;
            if (!string.IsNullOrEmpty(text))
            {
                target.Add((text, join));
            }
        }
    }

    private static string JoinTokens(List<(string Text, bool Join)> tokens)
    {
        var sb = new StringBuilder();
        foreach (var (text, join) in tokens)
        {
            if (sb.Length > 0 && !join && sb[^1] != '\n')
            {
                sb.Append(' ');
            }
            sb.Append(text);
        }
        return sb.ToString().Trim();
    }

    private string BuildFinalText() => JoinTokens(_committedWords);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _queue.Add(() =>
            {
                if (_sessionPtr != IntPtr.Zero)
                {
                    TinyAsrNative.tinyasr_session_free(_sessionPtr);
                    _sessionPtr = IntPtr.Zero;
                }
                if (_modelsPtr != IntPtr.Zero)
                {
                    TinyAsrNative.tinyasr_free(_modelsPtr);
                    _modelsPtr = IntPtr.Zero;
                }
            });
            _queue.CompleteAdding();
            _workerThread.Join(1000);
        }
        catch { }
        _queue.Dispose();
    }
}
