using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using NanoScribe.Asr;
using NanoScribe.Audio;
using NanoScribe.Polish;
using NanoScribe.Win32;

namespace NanoScribe;

public partial class MainWindow : Window
{
    private readonly TinyAsrEngine _engine;
    private readonly SmartPolishEngine _polishEngine;
    private readonly Action<int> _onMicChanged;
    private readonly Action<bool> _onSoundToggle;
    private readonly Action _onLanguagesChanged;
    private readonly Action<bool> _onEnhancedToggled;
    private bool _allowClose;
    private bool _initializing = true;
    private bool _updatingLangBox;
    private bool _updatingEnhancedToggle;
    private List<LanguageOption> _langOptions = new();

    private readonly SolidColorBrush _keyIdleBg = new(System.Windows.Media.Color.FromRgb(0x1D, 0x28, 0x36));
    private readonly SolidColorBrush _keyIdleBorder = new(System.Windows.Media.Color.FromArgb(0x55, 0x9F, 0xB4, 0xC4));
    private readonly SolidColorBrush _keyActiveBg = new(System.Windows.Media.Color.FromRgb(0x00, 0x97, 0xB8));
    private readonly SolidColorBrush _keyActiveBorder = new(System.Windows.Media.Color.FromRgb(0x1E, 0xE3, 0xFF));

    public MainWindow(
        TinyAsrEngine engine,
        SmartPolishEngine polishEngine,
        Action<int> onMicChanged,
        Action<bool> onSoundToggle,
        Action onLanguagesChanged,
        Action<bool> onEnhancedToggled)
    {
        _engine = engine;
        _polishEngine = polishEngine;
        _onMicChanged = onMicChanged;
        _onSoundToggle = onSoundToggle;
        _onLanguagesChanged = onLanguagesChanged;
        _onEnhancedToggled = onEnhancedToggled;
        InitializeComponent();

        LoadMicrophones();
        RefreshLanguages();

        bool initialEnhanced = _polishEngine.IsEnabled;
        ChkEnhancedIntelligence.IsChecked = initialEnhanced;
        PanelEnhancedOptions.Visibility = initialEnhanced ? Visibility.Visible : Visibility.Collapsed;
        TxtPersonalDictionary.Text = _polishEngine.CustomDictionaryWords;
        UpdateDictionaryPlaceholder();
        RefreshPolishUi();

        ChkStartWithWindows.IsChecked = StartupManager.IsEnabled();
        ChkLivePreview.IsChecked = AppPreferences.LiveTranscriptPreview;
        _initializing = false;
    }

    private void LoadMicrophones()
    {
        var devices = AudioRecorder.GetInputDevices();
        MicComboBox.Items.Clear();
        foreach (var d in devices)
        {
            MicComboBox.Items.Add(d.Name);
        }
        if (devices.Count > 0)
        {
            MicComboBox.SelectedIndex = 0;
            _onMicChanged(devices[0].DeviceNumber);
        }
        else
        {
            MicComboBox.Items.Add("No microphone detected");
            MicComboBox.SelectedIndex = 0;
        }
    }

    public void RefreshLanguages()
    {
        _updatingLangBox = true;
        _langOptions = _engine.PackManager.GetLanguageOptions();
        LangComboBox.ItemsSource = _langOptions;

        var (activePack, activeLang) = _engine.PackManager.GetActiveSelection();
        int idx = _langOptions.FindIndex(o =>
            o.PackFileName.Equals(activePack, StringComparison.OrdinalIgnoreCase) &&
            o.LangCode.Equals(activeLang, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = 0;

        LangComboBox.SelectedIndex = idx;
        var current = idx >= 0 && idx < _langOptions.Count ? _langOptions[idx] : null;
        BtnRemovePack.Visibility = current != null && !current.BuiltIn ? Visibility.Visible : Visibility.Collapsed;
        _updatingLangBox = false;
    }

    public void SetEngineStatus(bool ready, string? error)
    {
        var (_, activeLang) = _engine.PackManager.GetActiveSelection();
        if (ready)
        {
            TxtStatus.Text = $"Windows Speech To Text based on TinyASR • Ready ({activeLang})";
            TxtStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x48, 0xBB, 0x78));
        }
        else
        {
            TxtStatus.Text = $"TinyASR error: {error ?? "failed to initialize"}";
            TxtStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x65, 0x65));
        }
    }

    public void UpdateModifierKeys(bool ctrlDown, bool winDown)
    {
        KeyCtrl.Background = ctrlDown ? _keyActiveBg : _keyIdleBg;
        KeyCtrl.BorderBrush = ctrlDown ? _keyActiveBorder : _keyIdleBorder;

        KeyWin.Background = winDown ? _keyActiveBg : _keyIdleBg;
        KeyWin.BorderBrush = winDown ? _keyActiveBorder : _keyIdleBorder;
    }

    private void MicComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (MicComboBox.SelectedIndex >= 0)
        {
            _onMicChanged(MicComboBox.SelectedIndex);
        }
    }

    private async void LangComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _updatingLangBox) return;
        if (LangComboBox.SelectedItem is not LanguageOption opt) return;

        BtnRemovePack.Visibility = opt.BuiltIn ? Visibility.Collapsed : Visibility.Visible;
        var (curPack, curLang) = _engine.PackManager.GetActiveSelection();
        if (curPack.Equals(opt.PackFileName, StringComparison.OrdinalIgnoreCase) &&
            curLang.Equals(opt.LangCode, StringComparison.OrdinalIgnoreCase))
            return;

        TxtStatus.Text = $"Switching to {opt.DisplayName}…";
        bool ok = await _engine.SwitchLanguageAsync(opt.PackFileName, opt.LangCode);
        SetEngineStatus(ok, _engine.LastError);
        _onLanguagesChanged();
    }

    private async void BtnImportPack_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import TinyASR Language Pack",
            Filter = "TinyASR Models (*.tzf;*.tzf.gz)|*.tzf;*.tzf.gz|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != true) return;

        BtnImportPack.IsEnabled = false;
        TxtStatus.Text = "Importing & validating language pack…";
        var (ok, message) = await _engine.ImportPackAsync(dialog.FileName);
        BtnImportPack.IsEnabled = true;

        RefreshLanguages();
        SetEngineStatus(ok, ok ? null : message);
        _onLanguagesChanged();

        System.Windows.MessageBox.Show(
            message,
            ok ? "Language Pack Imported" : "Import Failed",
            MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void BtnRemovePack_Click(object sender, RoutedEventArgs e)
    {
        if (LangComboBox.SelectedItem is not LanguageOption opt || opt.BuiltIn) return;
        bool removed = await _engine.RemovePackAsync(opt.PackFileName);
        if (removed)
        {
            RefreshLanguages();
            SetEngineStatus(_engine.IsReady, _engine.LastError);
            _onLanguagesChanged();
        }
    }

    private void ModelsLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
        e.Handled = true;
    }

    private void ChkSoundFeedback_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _onSoundToggle(ChkSoundFeedback.IsChecked == true);
    }

    private void ChkLivePreview_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        AppPreferences.LiveTranscriptPreview = ChkLivePreview.IsChecked == true;
    }

    private void ChkStartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        StartupManager.SetEnabled(ChkStartWithWindows.IsChecked == true);
    }

    public void SyncEnhancedStateFromTray(bool enabled)
    {
        _updatingEnhancedToggle = true;
        ChkEnhancedIntelligence.IsChecked = enabled;
        PanelEnhancedOptions.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        RefreshPolishUi();
        _updatingEnhancedToggle = false;
    }

    private void RefreshPolishUi()
    {
        string? ggufName = _polishEngine.GetImportedGgufFileName();
        TxtPolishModelStatus.Inlines.Clear();
        if (ggufName != null)
        {
            long sizeMb = new System.IO.FileInfo(System.IO.Path.Combine(_polishEngine.PolishDir, ggufName)).Length / (1024L * 1024L);
            TxtPolishModelStatus.Inlines.Add(new System.Windows.Documents.Run("Enhanced AI ") { FontWeight = FontWeights.Bold });
            TxtPolishModelStatus.Inlines.Add(new System.Windows.Documents.Run("Plus")
            {
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0xE3, 0xFF))
            });
            TxtPolishModelStatus.Inlines.Add(new System.Windows.Documents.Run($" (Active • {ggufName} • {sizeMb} MB)")
            {
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9F, 0xB4, 0xC4))
            });

            BtnImportGguf.IsEnabled = false;
            BtnImportGguf.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x35, 0x44));
            BtnImportGguf.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7A, 0x8C, 0x9E));
            BtnRemoveGguf.Visibility = Visibility.Visible;
        }
        else
        {
            TxtPolishModelStatus.Inlines.Add(new System.Windows.Documents.Run("Enhanced AI Plus ") { FontWeight = FontWeights.Bold });
            TxtPolishModelStatus.Inlines.Add(new System.Windows.Documents.Run("(Inactive)")
            {
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9F, 0xB4, 0xC4))
            });

            BtnImportGguf.IsEnabled = true;
            BtnImportGguf.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x97, 0xB8));
            BtnImportGguf.Foreground = System.Windows.Media.Brushes.White;
            BtnRemoveGguf.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateDictionaryPlaceholder()
    {
        TxtPersonalDictionaryPlaceholder.Visibility = string.IsNullOrEmpty(TxtPersonalDictionary.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ChkEnhancedIntelligence_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing || _updatingEnhancedToggle) return;
        bool enabled = ChkEnhancedIntelligence.IsChecked == true;
        _polishEngine.IsEnabled = enabled;
        PanelEnhancedOptions.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        RefreshPolishUi();
        _onEnhancedToggled(enabled);
        ToastBannerWindow.ShowEnhancedStatus(enabled);
    }

    private async void BtnImportGguf_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Local GGUF AI Cleanup Model",
            Filter = "GGUF Models (*.gguf)|*.gguf|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != true) return;

        BtnImportGguf.IsEnabled = false;
        TxtPolishModelStatus.Text = "Importing & validating .gguf AI model…";
        var (ok, message) = await _polishEngine.ImportGgufAsync(dialog.FileName);
        BtnImportGguf.IsEnabled = true;
        RefreshPolishUi();

        System.Windows.MessageBox.Show(
            message,
            ok ? "AI Model Imported" : "Import Failed",
            MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void BtnRemoveGguf_Click(object sender, RoutedEventArgs e)
    {
        BtnRemoveGguf.IsEnabled = false;
        await _polishEngine.RemoveGgufAsync();
        BtnRemoveGguf.IsEnabled = true;
        RefreshPolishUi();
    }

    private void TxtPersonalDictionary_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateDictionaryPlaceholder();
        if (_initializing) return;
        _polishEngine.CustomDictionaryWords = TxtPersonalDictionary.Text;
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }
}
