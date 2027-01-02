using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace NanoScribe;

public enum HudState
{
    Idle,
    Recording,
    Processing
}

public partial class HudOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int BarCount = 11;
    private readonly WpfRectangle[] _bars = new WpfRectangle[BarCount];
    private readonly double[] _heights = new double[BarCount];
    private readonly double[] _envelope = new double[BarCount];

    private readonly SolidColorBrush _activeBrush = new(System.Windows.Media.Color.FromRgb(0x1E, 0xE3, 0xFF));
    private readonly SolidColorBrush _idleDotBrush = new(System.Windows.Media.Color.FromRgb(0x78, 0x90, 0xA4));
    private readonly SolidColorBrush _highlightBrush = new(System.Windows.Media.Color.FromArgb(0x66, 0xFB, 0xBF, 0x24));
    private readonly SolidColorBrush _highlightFgBrush = new(System.Windows.Media.Color.FromRgb(0xFF, 0xE0, 0x82));

    private volatile float _targetLevel;
    private double _phase;
    private double _spinnerAngle;
    private HudState _state = HudState.Idle;
    private bool _renderingHooked;

    public HudOverlayWindow()
    {
        InitializeComponent();
        BuildWaveformBars();
        BuildSpinnerSpokes();
        Loaded += (_, _) => PositionAbovePrimaryTaskbar();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(PositionAbovePrimaryTaskbar);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
        PositionAbovePrimaryTaskbar();
    }

    private void PositionAbovePrimaryTaskbar()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2.0;
        Top = workArea.Bottom - Height - 6.0;
    }

    private void BuildWaveformBars()
    {
        const double barW = 2.6;
        const double gap = 3.6;
        const double totalW = BarCount * barW + (BarCount - 1) * gap;
        double startX = (WaveCanvas.Width - totalW) / 2.0;

        for (int i = 0; i < BarCount; i++)
        {
            double norm = (double)i / (BarCount - 1);
            _envelope[i] = 0.36 + 0.64 * Math.Sin(norm * Math.PI);

            var rect = new WpfRectangle
            {
                Width = barW,
                Height = barW,
                RadiusX = barW / 2.0,
                RadiusY = barW / 2.0,
                Fill = _idleDotBrush
            };
            Canvas.SetLeft(rect, startX + i * (barW + gap));
            Canvas.SetTop(rect, (WaveCanvas.Height - barW) / 2.0);
            WaveCanvas.Children.Add(rect);
            _bars[i] = rect;
        }
    }

    private void BuildSpinnerSpokes()
    {
        const int spokes = 8;
        for (int i = 0; i < spokes; i++)
        {
            double angleRad = i * (2.0 * Math.PI / spokes);
            byte alpha = (byte)(70 + (185 * i / spokes));
            var line = new Line
            {
                X1 = 8 + Math.Cos(angleRad) * 3.5,
                Y1 = 8 + Math.Sin(angleRad) * 3.5,
                X2 = 8 + Math.Cos(angleRad) * 6.8,
                Y2 = 8 + Math.Sin(angleRad) * 6.8,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 0x1E, 0xE3, 0xFF)),
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            SpinnerCanvas.Children.Add(line);
        }
    }

    public void SetAudioLevel(float level)
    {
        _targetLevel = Math.Clamp(level, 0f, 1f);
    }

    public void UpdatePreviewByTokenIndex(bool visible, string status, string fullText, IReadOnlySet<int>? highlightIndices = null)
    {
        if (!visible)
        {
            PreviewCard.Visibility = Visibility.Collapsed;
            return;
        }
        PreviewCard.Visibility = Visibility.Visible;
        TxtPreviewStatus.Text = status;
        TxtPreviewBody.Inlines.Clear();

        if (string.IsNullOrEmpty(fullText))
            return;

        string[] tokens = fullText.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        // Find starting token index so we display roughly the trailing 600 chars without misaligning indices
        int startIdx = tokens.Length;
        int charCount = 0;
        while (startIdx > 0 && charCount < 600)
        {
            startIdx--;
            charCount += tokens[startIdx].Length + 1;
        }

        for (int i = startIdx; i < tokens.Length; i++)
        {
            if (i > startIdx) TxtPreviewBody.Inlines.Add(new Run(" "));
            var run = new Run(tokens[i]);
            if (highlightIndices != null && highlightIndices.Contains(i))
            {
                run.Background = _highlightBrush;
                run.Foreground = _highlightFgBrush;
            }
            TxtPreviewBody.Inlines.Add(run);
        }
    }

    public void UpdatePreview(bool visible, string status, string text, IReadOnlySet<string>? highlightWords = null)
    {
        if (!visible)
        {
            PreviewCard.Visibility = Visibility.Collapsed;
            return;
        }
        PreviewCard.Visibility = Visibility.Visible;
        TxtPreviewStatus.Text = status;
        TxtPreviewBody.Inlines.Clear();

        if (string.IsNullOrEmpty(text))
            return;

        if (text.Length > 600)
            text = text[^600..];

        if (highlightWords == null || highlightWords.Count == 0)
        {
            TxtPreviewBody.Inlines.Add(new Run(text));
            return;
        }

        string[] parts = text.Split(' ');
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) TxtPreviewBody.Inlines.Add(new Run(" "));
            string word = parts[i];
            var run = new Run(word);
            if (!string.IsNullOrEmpty(word) && highlightWords.Contains(word))
            {
                run.Background = _highlightBrush;
                run.Foreground = _highlightFgBrush;
            }
            TxtPreviewBody.Inlines.Add(run);
        }
    }

    public void SetState(HudState newState, bool keepPreviewVisible = false)
    {
        _state = newState;
        PositionAbovePrimaryTaskbar();

        switch (newState)
        {
            case HudState.Idle:
                IdleCapsule.Visibility = Visibility.Visible;
                ActivePill.Visibility = Visibility.Collapsed;
                SpinnerContainer.Visibility = Visibility.Collapsed;
                if (!keepPreviewVisible)
                    PreviewCard.Visibility = Visibility.Collapsed;
                _targetLevel = 0f;
                for (int i = 0; i < BarCount; i++) _heights[i] = 0;
                UnhookRendering();
                break;

            case HudState.Recording:
                IdleCapsule.Visibility = Visibility.Collapsed;
                ActivePill.Visibility = Visibility.Visible;
                SpinnerContainer.Visibility = Visibility.Collapsed;
                HookRendering();
                break;

            case HudState.Processing:
                IdleCapsule.Visibility = Visibility.Collapsed;
                ActivePill.Visibility = Visibility.Visible;
                SpinnerContainer.Visibility = Visibility.Visible;
                _targetLevel = 0.15f;
                HookRendering();
                break;
        }
    }

    private void HookRendering()
    {
        if (_renderingHooked) return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnRenderFrame;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked) return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnRenderFrame;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        _phase += 0.22;
        double lvl = _targetLevel;
        const double minH = 2.6;
        const double maxH = 16.5;

        for (int i = 0; i < BarCount; i++)
        {
            double ripple = 0.72 + 0.28 * Math.Sin(_phase + i * 0.72);
            double desired = Math.Clamp(lvl * _envelope[i] * ripple, 0.0, 1.0);
            double cur = _heights[i];
            double alpha = desired > cur ? 0.42 : 0.18;
            double next = cur + (desired - cur) * alpha;
            _heights[i] = next;

            double barH = minH + (maxH - minH) * next;
            _bars[i].Height = barH;
            _bars[i].Fill = next > 0.06 ? _activeBrush : _idleDotBrush;
            Canvas.SetTop(_bars[i], (WaveCanvas.Height - barH) / 2.0);
        }

        if (_state == HudState.Processing)
        {
            _spinnerAngle = (_spinnerAngle + 8.0) % 360.0;
            SpinnerRotate.Angle = _spinnerAngle;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        UnhookRendering();
        base.OnClosed(e);
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
