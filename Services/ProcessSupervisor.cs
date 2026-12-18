using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KioskBiz.Services
{
    public class ProcessSupervisor
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsDelegate lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private delegate bool EnumWindowsDelegate(IntPtr hWnd, IntPtr lParam);

        private const int SW_MAXIMIZE = 3;
        private const int SW_RESTORE = 9;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_COMMAND = 0x0111;
        private const int IDOK = 1;

        private readonly ConcurrentBag<int> _trackedProcessIds = new ConcurrentBag<int>();
        private CancellationTokenSource? _watcherCts;
        private bool _isDriveBlockActive = true;
        private bool _isLockdownActive = false;
        private bool _isPaused = false;

        public ProcessSupervisor()
        {
            StartWindowSupervisorWatcher();
        }

        public void SetDriveBlockActive(bool active)
        {
            _isDriveBlockActive = active;
        }

        public void SetLockdownActive(bool active)
        {
            _isLockdownActive = active;
        }

        public void PauseWatcher(bool pause)
        {
            _isPaused = pause;
        }

        public bool LaunchApplication(string executablePath, string arguments = "")
        {
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return false;
            }

            bool isUri = executablePath.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ||
                        executablePath.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
                        executablePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        executablePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (!isUri && !File.Exists(executablePath))
            {
                return false;
            }

            try
            {
                if (isUri)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = executablePath,
                            UseShellExecute = true
                        });
                        return true;
                    }
                    catch
                    {
                        // Fallback for ms- URIs if Microsoft Store app is not installed on this PC
                        string fallbackUrl = executablePath.ToLowerInvariant() switch
                        {
                            "ms-solitaire:" => "https://worldofsolitaire.com/",
                            "ms-minesweeper:" => "https://minesweeperonline.com/",
                            "ms-sudoku:" => "https://sudoku.com/",
                            _ => string.Empty
                        };

                        if (!string.IsNullOrEmpty(fallbackUrl))
                        {
                            Process.Start(new ProcessStartInfo { FileName = fallbackUrl, UseShellExecute = true });
                            return true;
                        }
                        return false;
                    }
                }

                string processName = Path.GetFileNameWithoutExtension(executablePath);

                // 1. Single Instance Check: If process is already running, focus existing window instead of duplicating
                Process[] existingProcs = Process.GetProcessesByName(processName);
                foreach (var existing in existingProcs)
                {
                    if (!existing.HasExited && existing.MainWindowHandle != IntPtr.Zero)
                    {
                        if (!_trackedProcessIds.Contains(existing.Id))
                        {
                            _trackedProcessIds.Add(existing.Id);
                        }

                        IntPtr existingHandle = existing.MainWindowHandle;
                        ShowWindow(existingHandle, SW_MAXIMIZE);
                        SetForegroundWindow(existingHandle);
                        return true;
                    }
                }

                // 2. Launch new instance if not running
                var startInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    Arguments = arguments ?? string.Empty,
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty
                };

                Process process = Process.Start(startInfo);
                if (process != null)
                {
                    _trackedProcessIds.Add(process.Id);

                    // Wait asynchronously for main window handle then bring to front maximized
                    Task.Run(async () =>
                    {
                        for (int i = 0; i < 20; i++)
                        {
                            await Task.Delay(250);
                            process.Refresh();
                            if (process.HasExited) break;

                            IntPtr handle = process.MainWindowHandle;
                            if (handle != IntPtr.Zero)
                            {
                                ShowWindow(handle, SW_MAXIMIZE);
                                SetForegroundWindow(handle);
                                break;
                            }
                        }
                    });

                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to launch process '{executablePath}': {ex.Message}");
            }

            return false;
        }

        private void StartWindowSupervisorWatcher()
        {
            _watcherCts = new CancellationTokenSource();
            var token = _watcherCts.Token;

            Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(300, token);

                    if (_isPaused) continue;

                    try
                    {
                        EnumWindows((hWnd, lParam) =>
                        {
                            if (_isPaused) return false;

                            StringBuilder sbTitle = new StringBuilder(256);
                            GetWindowText(hWnd, sbTitle, 256);
                            string title = sbTitle.ToString().Trim();

                            if (!string.IsNullOrEmpty(title))
                            {
                                string titleLower = title.ToLowerInvariant();

                                // Ignore KioskBiz main window, admin settings, password dialog, and Windows system shell elements
                                if (titleLower.Contains("kioskbiz") || 
                                    titleLower.Contains("administrator settings") ||
                                    titleLower.Contains("admin authorization") ||
                                    titleLower == "program manager" ||
                                    titleLower == "windows input experience")
                                {
                                    return true;
                                }

                                // Auto-Restore Minimized & Un-Maximized Document Windows for Tracked/Known Allowed Apps
                                GetWindowThreadProcessId(hWnd, out uint processId);
                                if (IsAppProcess(processId, titleLower))
                                {
                                    bool isDocumentWindow = titleLower.Contains(" - ") || 
                                                            titleLower.Contains("writer") || 
                                                            titleLower.Contains("calc") || 
                                                            titleLower.Contains("impress") || 
                                                            titleLower.Contains("word") || 
                                                            titleLower.Contains("excel") || 
                                                            titleLower.Contains("notepad") || 
                                                            titleLower.Contains("paint") ||
                                                            titleLower.Contains("acrobat") ||
                                                            titleLower.Contains("reader") ||
                                                            titleLower.Contains("pdf") ||
                                                            titleLower.Contains("solitaire") ||
                                                            titleLower.Contains("minesweeper") ||
                                                            titleLower.Contains("sudoku") ||
                                                            titleLower.Contains("mahjong") ||
                                                            titleLower.Contains("chess");

                                    if (isDocumentWindow && (IsIconic(hWnd) || !IsZoomed(hWnd)))
                                    {
                                        ShowWindow(hWnd, SW_MAXIMIZE);
                                        SetForegroundWindow(hWnd);
                                    }
                                }

                                // Microsoft Store & Store Prompt Interceptor (Block Store popups)
                                if (titleLower.Contains("microsoft store") || 
                                    titleLower == "store" || 
                                    titleLower.StartsWith("get an app") || 
                                    titleLower.Contains("ms-solitaire") ||
                                    titleLower.Contains("ms-minesweeper"))
                                {
                                    SendMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                                }

                                // Global Save As Dialog Interceptor
                                if (_isDriveBlockActive)
                                {
                                    if (titleLower == "save as" || 
                                        titleLower.StartsWith("save as") || 
                                        titleLower == "save file" || 
                                        titleLower == "save document" ||
                                        titleLower == "export as" ||
                                        titleLower == "save document as")
                                    {
                                        SendMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                                    }
                                }

                                // Kiosk Lockdown: Auto-dismiss OneDrive popups and Windows Bad Image / System Error dialogs
                                if (_isLockdownActive)
                                {
                                    bool isOneDrivePopup = titleLower.Contains("onedrive");
                                    bool isSystemErrorDialog = titleLower.EndsWith(" - bad image") ||
                                                               titleLower.Contains("bad image") ||
                                                               titleLower.EndsWith(" - system error") ||
                                                               titleLower.EndsWith(" - application error") ||
                                                               titleLower.EndsWith(" - entry point not found") ||
                                                               titleLower.EndsWith(" - ordinal not found") ||
                                                               titleLower.Contains("has stopped working");

                                    if (isOneDrivePopup || isSystemErrorDialog)
                                    {
                                        PostMessage(hWnd, WM_COMMAND, new IntPtr(IDOK), IntPtr.Zero);
                                        PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

                                        if (isOneDrivePopup)
                                        {
                                            DriveSecurityHelper.KillKioskOneDriveProcesses();
                                        }
                                    }
                                }
                            }
                            return true;
                        }, IntPtr.Zero);
                    }
                    catch { }
                }
            }, token);
        }

        private bool IsAppProcess(uint processId, string titleLower)
        {
            if (processId == 0) return false;

            if (_trackedProcessIds.Contains((int)processId)) return true;

            try
            {
                Process proc = Process.GetProcessById((int)processId);
                string procName = proc.ProcessName.ToLowerInvariant();

                if (procName.Contains("soffice") || procName.Contains("swriter") || procName.Contains("scalc") || procName.Contains("simpress") ||
                    procName.Contains("winword") || procName.Contains("excel") || procName.Contains("powerpnt") ||
                    procName.Contains("acrord") || procName.Contains("acrobat") ||
                    procName.Contains("notepad") || procName.Contains("mspaint") || procName.Contains("calc") ||
                    procName.Contains("chrome") || procName.Contains("firefox") ||
                    procName.Contains("solitaire") || procName.Contains("sol") || procName.Contains("minesweeper") ||
                    procName.Contains("sudoku") || procName.Contains("mahjong") || procName.Contains("chess"))
                {
                    return true;
                }
            }
            catch { }

            return false;
        }

        public void CloseAllTrackedProcesses()
        {
            // 1. Close tracked process IDs
            while (_trackedProcessIds.TryTake(out int pid))
            {
                try
                {
                    Process process = Process.GetProcessById(pid);
                    if (process != null && !process.HasExited)
                    {
                        if (!process.CloseMainWindow())
                        {
                            process.Kill(entireProcessTree: true);
                        }
                    }
                }
                catch { }
            }

            // 2. Comprehensive sweep: Close any remaining open guest apps or document windows
            string[] appProcessNames = new string[]
            {
                "soffice.bin", "soffice", "swriter", "scalc", "simpress",
                "winword", "excel", "powerpnt",
                "acrord32", "acrobat",
                "notepad", "mspaint", "calc",
                "solitaire", "sol", "minesweeper", "sudoku", "mahjong", "chess"
            };

            foreach (string name in appProcessNames)
            {
                try
                {
                    Process[] procs = Process.GetProcessesByName(name);
                    foreach (var proc in procs)
                    {
                        try
                        {
                            if (!proc.HasExited)
                            {
                                if (!proc.CloseMainWindow())
                                {
                                    proc.Kill(entireProcessTree: true);
                                }
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
    }
}
