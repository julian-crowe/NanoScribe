using System.Threading;
using System.Windows;
using NanoScribe.Asr;
using NanoScribe.Audio;
using NanoScribe.Polish;
using NanoScribe.Win32;
using Forms = System.Windows.Forms;

namespace NanoScribe;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private TinyAsrEngine? _engine;
    private SmartPolishEngine? _polishEngine;
    private AudioRecorder? _recorder;
    private SoundFeedback? _sounds;
    private GlobalHotkeyHook? _hotkeyHook;
    private HudOverlayWindow? _hud;
    private MainWindow? _mainWindow;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayLangMenu;
    private Forms.ToolStripMenuItem? _trayEnhancedItem;

    private int _selectedMicDevice;
    private volatile bool _isRecording;
    private volatile bool _isProcessing;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Local\\NanoScribe_Windows_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "NanoScribe is already running in the system tray.",
                "NanoScribe",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _engine = new TinyAsrEngine();
        _polishEngine = new SmartPolishEngine();
        _recorder = new AudioRecorder();
        _sounds = new SoundFeedback { Enabled = true };
        _hotkeyHook = new GlobalHotkeyHook();

        _recorder.AudioChunkReady += (pcm, count) => _engine.PushAudioAsync(pcm, count);
        _recorder.AudioLevelChanged += level => _hud?.SetAudioLevel(level);

        _hotkeyHook.ModifierStateChanged += (ctrl, win) =>
        {
            Dispatcher.BeginInvoke(() => _mainWindow?.UpdateModifierKeys(ctrl, win));
        };
        _hotkeyHook.HotkeyPressed += () => Dispatcher.BeginInvoke(OnHotkeyPressed);
        _hotkeyHook.HotkeyReleased += () => Dispatcher.BeginInvoke(OnHotkeyReleased);
        _hotkeyHook.HotkeyCancelled += () => Dispatcher.BeginInvoke(OnHotkeyCancelled);

        _hud = new HudOverlayWindow();
        _hud.Show();

        _mainWindow = new MainWindow(
            engine: _engine,
            polishEngine: _polishEngine,
            onMicChanged: deviceNum => _selectedMicDevice = deviceNum,
            onSoundToggle: enabled => { if (_sounds != null) _sounds.Enabled = enabled; },
            onLanguagesChanged: RefreshTrayLanguages,
            onEnhancedToggled: SyncTrayEnhancedItem);

        SetupTrayIcon();

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        _hotkeyHook.Start();

        bool ok = await _engine.InitializeAsync();
        _mainWindow.RefreshLanguages();
        _mainWindow.SetEngineStatus(ok, _engine.LastError);
        RefreshTrayLanguages();
    }

    private readonly List<string> _hybridRawSentences = new();
    private readonly Dictionary<int, string> _hybridPolishedSentences = new();
    private readonly Dictionary<string, string> _hybridSentenceCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _highlightExpiry = new(StringComparer.Ordinal);
    private string _livePartialDisplay = string.Empty;
    private string _lastDisplayedText = string.Empty;
    private string _previewStatus = "Listening…";
    private System.Windows.Threading.DispatcherTimer? _highlightClearTimer;
    private CancellationTokenSource? _previewDismissCts;

    private async void OnHotkeyPressed()
    {
        if (_isRecording || _isProcessing || _engine == null || !_engine.IsReady || _recorder == null)
            return;

        _previewDismissCts?.Cancel();
        _previewDismissCts = null;

        _isRecording = true;
        _hybridRawSentences.Clear();
        _hybridPolishedSentences.Clear();
        _hybridSentenceCache.Clear();
        _highlightExpiry.Clear();
        _livePartialDisplay = string.Empty;
        _lastDisplayedText = string.Empty;
        _previewStatus = "Listening…";
        bool previewOn = AppPreferences.LiveTranscriptPreview;

        _sounds?.PlayStart();
        _hud?.SetState(HudState.Recording);
        if (previewOn)
        {
            _hud?.UpdatePreview(true, _previewStatus, "");
        }

        // Preload Enhanced AI Plus .gguf model concurrently in the background while the user speaks
        var (_, activeLang) = _engine.PackManager.GetActiveSelection();
        _polishEngine?.WarmUpAsync(activeLang);

        bool hasGguf = _polishEngine != null && _polishEngine.IsEnabled && _polishEngine.GetImportedGgufFileName() != null;
        string? customWords = _polishEngine?.CustomDictionaryWords;
        var (ctxTitle, ctxBefore) = ContextReader.ReadActiveContext();

        _engine.CommitSentenceReceived -= OnEngineCommitSentence;
        _engine.LiveUpdateReceived -= OnEngineLiveUpdate;
        _engine.CommitSentenceReceived += OnEngineCommitSentence;
        _engine.LiveUpdateReceived += OnEngineLiveUpdate;

        bool startedSession = await _engine.StartSessionAsync(customWords, ctxTitle, ctxBefore);
        if (!startedSession || !_isRecording)
        {
            _engine.CommitSentenceReceived -= OnEngineCommitSentence;
            _engine.LiveUpdateReceived -= OnEngineLiveUpdate;
            _isRecording = false;
            _hud?.SetState(HudState.Idle);
            return;
        }

        if (!_recorder.Start(_selectedMicDevice))
        {
            _engine.CommitSentenceReceived -= OnEngineCommitSentence;
            _engine.LiveUpdateReceived -= OnEngineLiveUpdate;
            _engine.CancelSessionAsync();
            _isRecording = false;
            _hud?.SetState(HudState.Idle);
        }
    }

    private void OnEngineCommitSentence(int index, string rawText)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (!_isRecording && !_isProcessing) return;
            while (_hybridRawSentences.Count <= index) _hybridRawSentences.Add("");
            _hybridRawSentences[index] = rawText;

            if (_polishEngine != null && _polishEngine.IsEnabled)
            {
                string ruleCleaned = NanoScribe.Polish.RuleBasedCleaner.Clean(rawText, allowMultiLineLists: false);
                if (!string.Equals(ruleCleaned, rawText, StringComparison.Ordinal))
                {
                    MarkDiffWords(rawText, ruleCleaned);
                    _hybridPolishedSentences[index] = ruleCleaned;
                }

                var (_, activeLang) = _engine!.PackManager.GetActiveSelection();
                bool hasGguf = _polishEngine.GetImportedGgufFileName() != null;
                if (hasGguf && activeLang.Equals("en", StringComparison.OrdinalIgnoreCase))
                {
                    string polished = await _polishEngine.PolishAsync(rawText, activeLang, allowMultiLineLists: false);
                    if (!string.IsNullOrWhiteSpace(polished) && (_isRecording || _isProcessing))
                    {
                        string prev = _hybridPolishedSentences.TryGetValue(index, out var p) ? p : rawText;
                        MarkDiffWords(prev, polished);
                        _hybridPolishedSentences[index] = polished;
                        _hybridSentenceCache[rawText.Trim()] = polished.Trim();
                        _previewStatus = "Enhanced AI Plus";
                        RefreshPreviewDisplay();
                    }
                }
            }
            RefreshPreviewDisplay();
        });
    }

    private void OnEngineLiveUpdate(string committedText, string partialText)
    {
        if (!AppPreferences.LiveTranscriptPreview) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isRecording) return;
            _livePartialDisplay = (_polishEngine != null && _polishEngine.IsEnabled && !string.IsNullOrEmpty(partialText))
                ? NanoScribe.Polish.RuleBasedCleaner.Clean(partialText, allowMultiLineLists: false)
                : partialText;
            RefreshPreviewDisplay();
        });
    }

    private void MarkDiffWords(string before, string after)
    {
        var oldSet = new HashSet<string>(
            before.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                  .Select(w => w.Trim('.', ',', '!', '?', ';', ':', '"', '\'', '(', ')')),
            StringComparer.OrdinalIgnoreCase);

        DateTime expiry = DateTime.UtcNow.AddMilliseconds(1600);
        bool added = false;
        foreach (string w in after.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string clean = w.Trim('.', ',', '!', '?', ';', ':', '"', '\'', '(', ')').ToLowerInvariant();
            if (!string.IsNullOrEmpty(clean) && !oldSet.Contains(clean))
            {
                _highlightExpiry[clean] = expiry;
                added = true;
            }
        }

        if (added)
        {
            if (_highlightClearTimer == null)
            {
                _highlightClearTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(1680)
                };
                _highlightClearTimer.Tick += (_, _) =>
                {
                    _highlightClearTimer.Stop();
                    RefreshPreviewDisplay();
                };
            }
            _highlightClearTimer.Stop();
            _highlightClearTimer.Start();
        }
    }

    private void DetectScreenRevisions(string previous, string current)
    {
        if (string.IsNullOrEmpty(previous) || string.Equals(previous, current, StringComparison.Ordinal)) return;
        string[] oldTokens = previous.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        string[] newTokens = current.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (oldTokens.Length == 0 || newTokens.Length == 0) return;

        int overlap = Math.Min(oldTokens.Length, newTokens.Length);
        DateTime expiry = DateTime.UtcNow.AddMilliseconds(1600);
        bool added = false;
        for (int i = 0; i < overlap; i++)
        {
            string oldT = oldTokens[i];
            string newT = newTokens[i];
            if (!string.Equals(oldT, newT, StringComparison.Ordinal))
            {
                bool isGrowingLastWord = (i == oldTokens.Length - 1) &&
                    newT.StartsWith(oldT, StringComparison.OrdinalIgnoreCase) &&
                    newT.Length > oldT.Length &&
                    char.IsLetter(newT[^1]);
                if (!isGrowingLastWord)
                {
                    _highlightExpiry[newT] = expiry;
                    added = true;
                }
            }
        }

        if (added)
        {
            ScheduleHighlightClear();
        }
    }

    private void ScheduleHighlightClear()
    {
        if (_highlightClearTimer == null)
        {
            _highlightClearTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1680)
            };
            _highlightClearTimer.Tick += (_, _) =>
            {
                _highlightClearTimer.Stop();
                RefreshPreviewDisplay();
            };
        }
        _highlightClearTimer.Stop();
        _highlightClearTimer.Start();
    }

    private void RefreshPreviewDisplay()
    {
        if (!AppPreferences.LiveTranscriptPreview || (!_isRecording && !_isProcessing)) return;

        var parts = new List<string>();
        for (int i = 0; i < _hybridRawSentences.Count; i++)
        {
            string seg = _hybridPolishedSentences.TryGetValue(i, out var p) ? p : _hybridRawSentences[i];
            if (!string.IsNullOrWhiteSpace(seg)) parts.Add(seg);
        }
        if (!string.IsNullOrWhiteSpace(_livePartialDisplay)) parts.Add(_livePartialDisplay);

        string combined = string.Join(" ", parts);
        DetectScreenRevisions(_lastDisplayedText, combined);
        _lastDisplayedText = combined;

        DateTime now = DateTime.UtcNow;
        var expired = _highlightExpiry.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList();
        foreach (var k in expired) _highlightExpiry.Remove(k);

        _hud?.UpdatePreview(true, _previewStatus, combined, _highlightExpiry.Keys.ToHashSet(StringComparer.Ordinal));
    }

    private async void OnHotkeyReleased()
    {
        if (!_isRecording || _engine == null || _recorder == null) return;

        _engine.CommitSentenceReceived -= OnEngineCommitSentence;
        _engine.LiveUpdateReceived -= OnEngineLiveUpdate;

        _isRecording = false;
        _isProcessing = true;
        _sounds?.PlayStop();
        _recorder.Stop();
        _hud?.SetState(HudState.Processing);

        bool previewOn = AppPreferences.LiveTranscriptPreview;
        bool hasGguf = _polishEngine != null && _polishEngine.IsEnabled && _polishEngine.GetImportedGgufFileName() != null;
        if (previewOn)
        {
            _previewStatus = hasGguf ? "Polishing…" : "Finishing…";
            RefreshPreviewDisplay();
        }

        bool keepPreviewBriefly = false;
        try
        {
            string rawTranscript = await _engine.FinishSessionAsync();
            if (!string.IsNullOrWhiteSpace(rawTranscript))
            {
                string finalTranscript = rawTranscript;
                if (_polishEngine != null && _polishEngine.IsEnabled)
                {
                    var (_, activeLang) = _engine.PackManager.GetActiveSelection();
                    // Preserve TinyPar paragraph breaks (\n\n) by polishing paragraph-by-paragraph
                    // and reusing any background-polished sentences from Hybrid Mode C!
                    string normalized = rawTranscript.Replace("\r\n", "\n");
                    string[] paragraphs = normalized.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
                    var polishedParagraphs = new List<string>(paragraphs.Length);

                    foreach (string para in paragraphs)
                    {
                        string trimmedPara = para.Trim();
                        if (string.IsNullOrEmpty(trimmedPara)) continue;

                        if (hasGguf && _hybridSentenceCache.TryGetValue(trimmedPara, out var exactCached))
                        {
                            polishedParagraphs.Add(exactCached);
                        }
                        else if (hasGguf && _hybridSentenceCache.Count > 0)
                        {
                            // Substitute any already-polished sentences; only send uncached remainder to S1-mini
                            string working = trimmedPara;
                            bool allCovered = true;
                            var segments = new List<(string Text, bool Cached)>();
                            int cursor = 0;
                            foreach (var rawSent in _hybridRawSentences)
                            {
                                if (string.IsNullOrWhiteSpace(rawSent)) continue;
                                int pos = working.IndexOf(rawSent, cursor, StringComparison.Ordinal);
                                if (pos >= 0 && _hybridSentenceCache.TryGetValue(rawSent.Trim(), out var cachedSent))
                                {
                                    if (pos > cursor)
                                    {
                                        string gap = working[cursor..pos].Trim();
                                        if (!string.IsNullOrEmpty(gap)) { segments.Add((gap, false)); allCovered = false; }
                                    }
                                    segments.Add((cachedSent, true));
                                    cursor = pos + rawSent.Length;
                                }
                            }
                            if (cursor < working.Length)
                            {
                                string tail = working[cursor..].Trim();
                                if (!string.IsNullOrEmpty(tail)) { segments.Add((tail, false)); allCovered = false; }
                            }

                            if (segments.Count > 0 && allCovered)
                            {
                                polishedParagraphs.Add(string.Join(" ", segments.Select(s => s.Text)));
                            }
                            else if (segments.Count > 0 && segments.Any(s => s.Cached))
                            {
                                var rebuilt = new List<string>(segments.Count);
                                foreach (var seg in segments)
                                {
                                    rebuilt.Add(seg.Cached
                                        ? seg.Text
                                        : await _polishEngine.PolishAsync(seg.Text, activeLang, allowMultiLineLists: true));
                                }
                                polishedParagraphs.Add(string.Join(" ", rebuilt));
                            }
                            else
                            {
                                polishedParagraphs.Add(await _polishEngine.PolishAsync(trimmedPara, activeLang, allowMultiLineLists: true));
                            }
                        }
                        else
                        {
                            polishedParagraphs.Add(await _polishEngine.PolishAsync(trimmedPara, activeLang, allowMultiLineLists: true));
                        }
                    }

                    finalTranscript = string.Join("\r\n\r\n", polishedParagraphs);
                }

                if (!string.IsNullOrWhiteSpace(finalTranscript))
                {
                    // Paste IMMEDIATELY with zero artificial delay!
                    await TextInjector.PasteTextAsync(finalTranscript);

                    if (previewOn)
                    {
                        MarkDiffWords(rawTranscript, finalTranscript);
                        _hybridRawSentences.Clear();
                        _hybridPolishedSentences.Clear();
                        _livePartialDisplay = finalTranscript;
                        _previewStatus = _highlightExpiry.Count > 0 ? "Enhanced AI Applied" : "Done";
                        RefreshPreviewDisplay();
                        keepPreviewBriefly = true;
                    }
                }
            }
        }
        finally
        {
            _isProcessing = false;
            if (keepPreviewBriefly)
            {
                _hud?.SetState(HudState.Idle, keepPreviewVisible: true);
                var cts = new CancellationTokenSource();
                _previewDismissCts = cts;
                int holdMs = _highlightExpiry.Count > 0 ? 1500 : 450;
                _ = Task.Delay(holdMs, cts.Token).ContinueWith(_ =>
                {
                    if (!cts.IsCancellationRequested)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!_isRecording && !_isProcessing)
                                _hud?.UpdatePreview(false, "", "");
                        });
                    }
                });
            }
            else
            {
                _hud?.SetState(HudState.Idle);
            }
        }
    }

    private void OnHotkeyCancelled()
    {
        if (_isProcessing)
        {
            _polishEngine?.AbortCurrent();
        }
        if (!_isRecording) return;
        _isRecording = false;
        _recorder?.Stop();
        _engine?.CancelSessionAsync();
        _hud?.SetState(HudState.Idle);
    }

    private void SetupTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open NanoScribe", null, (_, _) => ShowMainWindow());

        _trayLangMenu = new Forms.ToolStripMenuItem("Language");
        menu.Items.Add(_trayLangMenu);

        _trayEnhancedItem = new Forms.ToolStripMenuItem("Enhanced AI Processing")
        {
            Checked = _polishEngine?.IsEnabled == true
        };
        _trayEnhancedItem.Click += (_, _) =>
        {
            if (_polishEngine == null) return;
            bool next = !_polishEngine.IsEnabled;
            _polishEngine.IsEnabled = next;
            _trayEnhancedItem.Checked = next;
            Dispatcher.Invoke(() =>
            {
                _mainWindow?.SyncEnhancedStateFromTray(next);
                ToastBannerWindow.ShowEnhancedStatus(next);
            });
        };
        menu.Items.Add(_trayEnhancedItem);

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit NanoScribe", null, (_, _) => ExitApplication());

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = TrayIconHelper.CreateNanoScribeIcon(),
            Text = "NanoScribe — Hold Ctrl + Win to dictate",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
        RefreshTrayLanguages();
    }

    private void SyncTrayEnhancedItem(bool enabled)
    {
        if (_trayEnhancedItem != null)
        {
            _trayEnhancedItem.Checked = enabled;
        }
    }

    private void RefreshTrayLanguages()
    {
        if (_trayLangMenu == null || _engine == null) return;
        _trayLangMenu.DropDownItems.Clear();

        var (activePack, activeLang) = _engine.PackManager.GetActiveSelection();
        foreach (var opt in _engine.PackManager.GetLanguageOptions())
        {
            var item = new Forms.ToolStripMenuItem(opt.DisplayName)
            {
                Checked = opt.PackFileName.Equals(activePack, StringComparison.OrdinalIgnoreCase) &&
                          opt.LangCode.Equals(activeLang, StringComparison.OrdinalIgnoreCase)
            };
            var captured = opt;
            item.Click += async (_, _) =>
            {
                bool ok = await _engine.SwitchLanguageAsync(captured.PackFileName, captured.LangCode);
                Dispatcher.Invoke(() =>
                {
                    _mainWindow?.RefreshLanguages();
                    _mainWindow?.SetEngineStatus(ok, _engine.LastError);
                    RefreshTrayLanguages();
                });
            };
            _trayLangMenu.DropDownItems.Add(item);
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public void ExitApplication()
    {
        _hotkeyHook?.Dispose();
        _recorder?.Dispose();
        _polishEngine?.Dispose();
        _engine?.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        ToastBannerWindow.CloseShared();
        _hud?.Close();
        _mainWindow?.ForceClose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
