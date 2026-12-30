using System.Threading;
using System.Windows;
using NanoScribe.Asr;
using NanoScribe.Audio;
using NanoScribe.Win32;
using Forms = System.Windows.Forms;

namespace NanoScribe;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private TinyAsrEngine? _engine;
    private AudioRecorder? _recorder;
    private SoundFeedback? _sounds;
    private GlobalHotkeyHook? _hotkeyHook;
    private HudOverlayWindow? _hud;
    private MainWindow? _mainWindow;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayLangMenu;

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
            onMicChanged: deviceNum => _selectedMicDevice = deviceNum,
            onSoundToggle: enabled => { if (_sounds != null) _sounds.Enabled = enabled; },
            onLanguagesChanged: RefreshTrayLanguages);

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

    private async void OnHotkeyPressed()
    {
        if (_isRecording || _isProcessing || _engine == null || !_engine.IsReady || _recorder == null)
            return;

        _isRecording = true;
        _sounds?.PlayStart();
        _hud?.SetState(HudState.Recording);

        bool startedSession = await _engine.StartSessionAsync();
        if (!startedSession || !_isRecording)
        {
            _isRecording = false;
            _hud?.SetState(HudState.Idle);
            return;
        }

        if (!_recorder.Start(_selectedMicDevice))
        {
            _engine.CancelSessionAsync();
            _isRecording = false;
            _hud?.SetState(HudState.Idle);
        }
    }

    private async void OnHotkeyReleased()
    {
        if (!_isRecording || _engine == null || _recorder == null) return;

        _isRecording = false;
        _isProcessing = true;
        _sounds?.PlayStop();
        _recorder.Stop();
        _hud?.SetState(HudState.Processing);

        try
        {
            string transcript = await _engine.FinishSessionAsync();
            if (!string.IsNullOrWhiteSpace(transcript))
            {
                await TextInjector.PasteTextAsync(transcript);
            }
        }
        finally
        {
            _isProcessing = false;
            _hud?.SetState(HudState.Idle);
        }
    }

    private void OnHotkeyCancelled()
    {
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
        _engine?.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _hud?.Close();
        _mainWindow?.ForceClose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
