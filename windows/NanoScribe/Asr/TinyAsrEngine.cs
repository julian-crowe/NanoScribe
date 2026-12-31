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

    public Task<bool> StartSessionAsync(string? customWords = null)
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

            if (!string.IsNullOrWhiteSpace(customWords))
            {
                TinyAsrNative.tinyasr_session_set_context(_sessionPtr, null, customWords, null, 1.3f);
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

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var typeProp)) continue;
                string? type = typeProp.GetString();
                if (type != "commit" && type != "replace") continue;

                if (type == "replace") _committedWords.Clear();
                if (!item.TryGetProperty("words", out var wordsEl) || wordsEl.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var w in wordsEl.EnumerateArray())
                {
                    string text = w.TryGetProperty("text", out var t) ? (t.GetString() ?? "") : "";
                    bool join = w.TryGetProperty("join", out var j) && j.ValueKind == JsonValueKind.True;
                    if (!string.IsNullOrEmpty(text))
                    {
                        _committedWords.Add((text, join));
                    }
                }
            }
        }
        catch { }
    }

    private string BuildFinalText()
    {
        var sb = new StringBuilder();
        foreach (var (text, join) in _committedWords)
        {
            if (sb.Length > 0 && !join && sb[^1] != '\n')
            {
                sb.Append(' ');
            }
            sb.Append(text);
        }
        return sb.ToString().Trim();
    }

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
