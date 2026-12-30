using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NanoScribe.Win32;

/// <summary>
/// Global Win32 low-level keyboard hook (WH_KEYBOARD_LL) for hold-to-talk Ctrl + Win.
/// Suppresses accidental Start Menu activation on Win release and cancels cleanly if
/// another key (such as Ctrl+Win+Arrow for virtual desktops) is pressed.
/// </summary>
public sealed class GlobalHotkeyHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const ushort VK_MASK_DUMMY = 0xE8; // Unassigned VK to suppress Start Menu on Win release

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private readonly LowLevelKeyboardProc _proc;
    private IntPtr _hookId = IntPtr.Zero;

    private bool _lCtrlDown;
    private bool _rCtrlDown;
    private bool _lWinDown;
    private bool _rWinDown;
    private bool _dictationActive;

    public bool IsCtrlDown => _lCtrlDown || _rCtrlDown;
    public bool IsWinDown => _lWinDown || _rWinDown;

    public event Action<bool, bool>? ModifierStateChanged;
    public event Action? HotkeyPressed;
    public event Action? HotkeyReleased;
    public event Action? HotkeyCancelled;

    public GlobalHotkeyHook()
    {
        _proc = HookCallback;
    }

    public void Start()
    {
        if (_hookId != IntPtr.Zero) return;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        IntPtr hMod = curModule != null ? GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            bool isDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool isUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

            if (isDown || isUp)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                // Ignore injected synthetic keys (such as our Start-menu mask or Ctrl+V paste)
                const uint LLKHF_INJECTED = 0x10;
                if ((info.flags & LLKHF_INJECTED) == 0)
                {
                    int vk = (int)info.vkCode;
                    bool wasCtrl = IsCtrlDown;
                    bool wasWin = IsWinDown;

                    bool isTrackedModifier = true;
                    switch (vk)
                    {
                        case VK_LCONTROL: _lCtrlDown = isDown; break;
                        case VK_RCONTROL: _rCtrlDown = isDown; break;
                        case VK_LWIN: _lWinDown = isDown; break;
                        case VK_RWIN: _rWinDown = isDown; break;
                        default: isTrackedModifier = false; break;
                    }

                    if (isTrackedModifier)
                    {
                        bool nowCtrl = IsCtrlDown;
                        bool nowWin = IsWinDown;

                        if (nowCtrl != wasCtrl || nowWin != wasWin)
                        {
                            ModifierStateChanged?.Invoke(nowCtrl, nowWin);
                        }

                        if (!_dictationActive && nowCtrl && nowWin)
                        {
                            _dictationActive = true;
                            SuppressStartMenu();
                            HotkeyPressed?.Invoke();
                        }
                        else if (_dictationActive && (!nowCtrl || !nowWin))
                        {
                            _dictationActive = false;
                            if (!nowWin && wasWin)
                            {
                                SuppressStartMenu();
                            }
                            HotkeyReleased?.Invoke();
                        }
                    }
                    else if (_dictationActive && isDown)
                    {
                        // User pressed another key (e.g. Ctrl+Win+Arrow for virtual desktop) -> cancel dictation
                        _dictationActive = false;
                        HotkeyCancelled?.Invoke();
                    }
                }
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private static void SuppressStartMenu()
    {
        // Sending an unassigned virtual key while Win is held prevents Windows Explorer
        // from opening the Start Menu when the Win key is released.
        var inputs = new INPUT[2];
        inputs[0].type = 1; // INPUT_KEYBOARD
        inputs[0].U.ki.wVk = VK_MASK_DUMMY;
        inputs[0].U.ki.dwFlags = 0;

        inputs[1].type = 1;
        inputs[1].U.ki.wVk = VK_MASK_DUMMY;
        inputs[1].U.ki.dwFlags = 0x0002; // KEYEVENTF_KEYUP

        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
