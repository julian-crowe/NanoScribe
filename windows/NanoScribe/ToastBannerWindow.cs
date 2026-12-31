using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace NanoScribe;

/// <summary>
/// Non-activating, click-through Windows 11 floating toast pill that flashes
/// "Enhanced Intelligence ON" / "Enhanced Intelligence OFF" (with ON/OFF in bold)
/// for ~1.8 seconds above the primary taskbar whenever toggled.
/// </summary>
public sealed class ToastBannerWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static ToastBannerWindow? _current;

    private readonly Border _pill;
    private readonly Run _stateRun;
    private readonly DispatcherTimer _hideTimer;

    private ToastBannerWindow()
    {
        Width = 300;
        Height = 56;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;
        ShowActivated = false;

        var textBlock = new TextBlock
        {
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 14,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0xF6, 0xFA)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        textBlock.Inlines.Add(new Run("Enhanced Intelligence "));
        _stateRun = new Run("ON") { FontWeight = FontWeights.Bold };
        textBlock.Inlines.Add(_stateRun);

        _pill = new Border
        {
            CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF4, 0x16, 0x22, 0x30)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, 0x1E, 0xE3, 0xFF)),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(20, 9, 20, 9),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
            Child = textBlock
        };

        Content = _pill;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1650) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
            fadeOut.Completed += (_, _) => Hide();
            _pill.BeginAnimation(OpacityProperty, fadeOut);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
    }

    public static void ShowEnhancedStatus(bool enabled)
    {
        _current ??= new ToastBannerWindow();
        _current.Present(enabled);
    }

    public static void CloseShared()
    {
        if (_current != null)
        {
            _current._hideTimer.Stop();
            _current.Close();
            _current = null;
        }
    }

    private void Present(bool enabled)
    {
        _hideTimer.Stop();
        _stateRun.Text = enabled ? "ON" : "OFF";
        _stateRun.Foreground = enabled
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0xE3, 0xFF))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9F, 0xB4, 0xC4));

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2.0;
        Top = workArea.Bottom - Height - 52.0;

        if (!IsVisible) Show();

        _pill.BeginAnimation(OpacityProperty, null);
        _pill.Opacity = 0;
        var fadeIn = new DoubleAnimation(1, TimeSpan.FromMilliseconds(140));
        _pill.BeginAnimation(OpacityProperty, fadeIn);
        _hideTimer.Start();
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
