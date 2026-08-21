using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace KioskBiz.Services
{
    public class KeyboardHook : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;

        private const int VK_TAB = 0x09;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_F4 = 0x73;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const int VK_K = 0x4B;

        public event EventHandler? AdminHotkeyPressed;

        private IntPtr _hookID = IntPtr.Zero;
        private LowLevelKeyboardProc _proc;
        private bool _isLockdownEnabled = false;

        public KeyboardHook()
        {
            _proc = HookCallback;
        }

        public void EnableLockdown(bool enable)
        {
            _isLockdownEnabled = enable;
            if (enable && _hookID == IntPtr.Zero)
            {
                _hookID = SetHook(_proc);
            }
            else if (!enable && _hookID != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookID);
                _hookID = IntPtr.Zero;
            }
        }

        private IntPtr SetHook(LowLevelKeyboardProc proc)
        {
            using (Process curProcess = Process.GetCurrentProcess())
            {
                if (curProcess.MainModule != null)
                {
                    return SetWindowsHookEx(WH_KEYBOARD_LL, proc,
                        GetModuleHandle(curProcess.MainModule.ModuleName), 0);
                }
            }
            return IntPtr.Zero;
        }

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int vkCode = Marshal.ReadInt32(lParam);

                bool isAltPressed = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;
                bool isCtrlPressed = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
                bool isShiftPressed = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

                // Detect Admin Hotkey: Ctrl + Shift + Alt + K
                if (isCtrlPressed && isShiftPressed && isAltPressed && vkCode == VK_K)
                {
                    if (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN)
                    {
                        AdminHotkeyPressed?.Invoke(this, EventArgs.Empty);
                    }
                    return (IntPtr)1; // Consume key
                }

                // If Lockdown is enabled, suppress Windows system shortcuts
                if (_isLockdownEnabled)
                {
                    // Block Windows keys
                    if (vkCode == VK_LWIN || vkCode == VK_RWIN)
                    {
                        return (IntPtr)1;
                    }

                    // Block Alt + Tab, Alt + Esc, Alt + F4
                    if (isAltPressed && (vkCode == VK_TAB || vkCode == VK_ESCAPE || vkCode == VK_F4))
                    {
                        return (IntPtr)1;
                    }

                    // Block Ctrl + Esc, Ctrl + Shift + Esc
                    if (isCtrlPressed && vkCode == VK_ESCAPE)
                    {
                        return (IntPtr)1;
                    }
                }
            }

            return CallNextHookEx(_hookID, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            if (_hookID != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookID);
                _hookID = IntPtr.Zero;
            }
        }

        #region Native Win32 API Imports
        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);
        #endregion
    }
}
