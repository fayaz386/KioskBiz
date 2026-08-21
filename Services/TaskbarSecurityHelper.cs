using System;
using System.Runtime.InteropServices;

namespace KioskBiz.Services
{
    public class TaskbarSecurityHelper
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SW_HIDE = 0;
        private const int SW_SHOW = 5;

        public static void SetTaskbarVisible(bool visible)
        {
            try
            {
                IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
                IntPtr secondaryTaskbar = FindWindow("Shell_SecondaryTrayWnd", null);

                if (taskbar != IntPtr.Zero)
                {
                    ShowWindow(taskbar, visible ? SW_SHOW : SW_HIDE);
                }
                if (secondaryTaskbar != IntPtr.Zero)
                {
                    ShowWindow(secondaryTaskbar, visible ? SW_SHOW : SW_HIDE);
                }
            }
            catch { }
        }
    }
}
