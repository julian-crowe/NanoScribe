using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace NanoScribe.Win32;

/// <summary>
/// Lightweight, zero-network local context reader for TinyASR context biasing.
/// Reads the focused window title via Win32 and up to 500 chars before the caret via
/// Windows UI Automation (skipping password controls, bounded by a strict 40 ms timeout).
/// </summary>
internal static class ContextReader
{
    private const int MaxCaretContextChars = 500;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    public static (string? WindowTitle, string? TextBeforeCaret) ReadActiveContext()
    {
        string? title = null;
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero)
            {
                var sb = new StringBuilder(256);
                int len = GetWindowText(hwnd, sb, sb.Capacity);
                if (len > 0)
                {
                    string raw = sb.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(raw))
                        title = raw;
                }
            }
        }
        catch { }

        string? beforeCaret = null;
        try
        {
            var task = Task.Run(ReadTextBeforeCaretSafe);
            if (task.Wait(40))
            {
                beforeCaret = task.Result;
            }
        }
        catch { }

        return (title, beforeCaret);
    }

    private static string? ReadTextBeforeCaretSafe()
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null) return null;

            // Strictly skip password fields
            if (focused.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty) is bool isPwd && isPwd)
                return null;

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out object? tpObj) && tpObj is TextPattern tp)
            {
                var ranges = tp.GetSelection();
                if (ranges != null && ranges.Length > 0)
                {
                    var range = ranges[0].Clone();
                    range.MoveEndpointByRange(System.Windows.Automation.Text.TextPatternRangeEndpoint.Start, tp.DocumentRange, System.Windows.Automation.Text.TextPatternRangeEndpoint.Start);
                    string text = range.GetText(MaxCaretContextChars * 2);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        text = text.Replace("\r", " ").Replace("\n", " ").Trim();
                        return text.Length > MaxCaretContextChars ? text[^MaxCaretContextChars..] : text;
                    }
                }
            }
            else if (focused.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                string val = vp.Current.Value ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    val = val.Replace("\r", " ").Replace("\n", " ").Trim();
                    return val.Length > MaxCaretContextChars ? val[^MaxCaretContextChars..] : val;
                }
            }
        }
        catch { }
        return null;
    }
}
