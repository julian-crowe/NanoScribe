using System.Runtime.InteropServices;
using System.Windows;

namespace NanoScribe.Win32;

/// <summary>
/// Pastes transcribed text into whichever Windows input box currently has focus
/// by temporarily placing it on the clipboard, sending Ctrl+V via SendInput,
/// and restoring the previous clipboard text afterwards.
/// </summary>
public static class TextInjector
{
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_RCONTROL = 0xA3;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;
    private const ushort VK_V = 0x56;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    public static async Task PasteTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        string? previousText = null;
        bool hadText = false;

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    previousText = System.Windows.Clipboard.GetText();
                    hadText = true;
                }
                System.Windows.Clipboard.SetText(text);
            }
            catch
            {
                // Retry once if clipboard was briefly locked by another app
                Thread.Sleep(25);
                try { System.Windows.Clipboard.SetText(text); } catch { }
            }
        });

        // Brief settle so any held Ctrl/Win release finishes cleanly before Ctrl+V
        await Task.Delay(35);

        SendCtrlV();

        if (hadText && previousText != null)
        {
            await Task.Delay(180);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                try { System.Windows.Clipboard.SetText(previousText); } catch { }
            });
        }
    }

    private static void SendCtrlV()
    {
        // Ensure Win/Ctrl keys are released first so Windows never sees Win+Ctrl+V
        var inputs = new List<INPUT>(8);
        AddKeyUpIfDown(inputs, VK_LWIN);
        AddKeyUpIfDown(inputs, VK_RWIN);
        AddKeyUpIfDown(inputs, VK_LCONTROL);
        AddKeyUpIfDown(inputs, VK_RCONTROL);

        inputs.Add(MakeKey(VK_CONTROL, false));
        inputs.Add(MakeKey(VK_V, false));
        inputs.Add(MakeKey(VK_V, true));
        inputs.Add(MakeKey(VK_CONTROL, true));

        var arr = inputs.ToArray();
        SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
    }

    private static void AddKeyUpIfDown(List<INPUT> list, ushort vk)
    {
        if ((GetAsyncKeyState(vk) & 0x8000) != 0)
        {
            list.Add(MakeKey(vk, true));
        }
    }

    private static INPUT MakeKey(ushort vk, bool keyUp)
    {
        var input = new INPUT { type = 1 };
        input.U.ki.wVk = vk;
        input.U.ki.dwFlags = keyUp ? KEYEVENTF_KEYUP : 0;
        return input;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
