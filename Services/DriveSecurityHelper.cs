using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace KioskBiz.Services
{
    public class DriveSecurityHelper
    {
        private const string ExplorerPoliciesKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        private const string Comdlg32PoliciesKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Comdlg32";
        private static int _oneDriveTasksCleaned = 0;

        public static bool IsAdminUserLoggedOn()
        {
            try
            {
                var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsDriveAccessBlocked()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(ExplorerPoliciesKey))
                {
                    if (key != null)
                    {
                        var val = key.GetValue("NoViewOnDrive");
                        return val != null && Convert.ToInt32(val) == 0x03FFFFFF;
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool SetDriveAccessBlocked(bool block, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                // Set HKCU Explorer Policies
                using (RegistryKey hkcuKey = Registry.CurrentUser.CreateSubKey(ExplorerPoliciesKey))
                {
                    if (hkcuKey != null)
                    {
                        if (block)
                        {
                            // 0x03FFFFFF (67108863) hides & blocks drives A through Z and network shares
                            hkcuKey.SetValue("NoViewOnDrive", 0x03FFFFFF, RegistryValueKind.DWord);
                            hkcuKey.SetValue("NoDrives", 0x03FFFFFF, RegistryValueKind.DWord);
                            hkcuKey.SetValue("NoRun", 1, RegistryValueKind.DWord);
                            hkcuKey.SetValue("NoSave", 1, RegistryValueKind.DWord);
                            hkcuKey.SetValue("NoCommonDialogs", 1, RegistryValueKind.DWord);
                            hkcuKey.SetValue("NoFileMenu", 1, RegistryValueKind.DWord);
                        }
                        else
                        {
                            hkcuKey.DeleteValue("NoViewOnDrive", false);
                            hkcuKey.DeleteValue("NoDrives", false);
                            hkcuKey.DeleteValue("NoRun", false);
                            hkcuKey.DeleteValue("NoSave", false);
                            hkcuKey.DeleteValue("NoCommonDialogs", false);
                            hkcuKey.DeleteValue("NoFileMenu", false);
                        }
                    }
                }

                // Set HKCU Comdlg32 File Dialog Policies
                using (RegistryKey comKey = Registry.CurrentUser.CreateSubKey(Comdlg32PoliciesKey))
                {
                    if (comKey != null)
                    {
                        if (block)
                        {
                            comKey.SetValue("NoFileMru", 1, RegistryValueKind.DWord);
                            comKey.SetValue("NoPlacesBar", 1, RegistryValueKind.DWord);
                            comKey.SetValue("NoFileSave", 1, RegistryValueKind.DWord);
                        }
                        else
                        {
                            comKey.DeleteValue("NoFileMru", false);
                            comKey.DeleteValue("NoPlacesBar", false);
                            comKey.DeleteValue("NoFileSave", false);
                        }
                    }
                }

                // Clean HKLM Explorer Policies if present
                try
                {
                    using (RegistryKey hklmKey = Registry.LocalMachine.OpenSubKey(ExplorerPoliciesKey, true))
                    {
                        if (hklmKey != null)
                        {
                            if (!block)
                            {
                                hklmKey.DeleteValue("NoViewOnDrive", false);
                                hklmKey.DeleteValue("NoDrives", false);
                                hklmKey.DeleteValue("NoRun", false);
                                hklmKey.DeleteValue("NoSave", false);
                                hklmKey.DeleteValue("NoCommonDialogs", false);
                                hklmKey.DeleteValue("NoFileMenu", false);
                            }
                        }
                    }
                }
                catch { }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
            }
            return false;
        }

        public static void SetWindowsNotificationsDisabled(bool disable)
        {
            try
            {
                // Disable Windows toast notifications & banners for current user (KioskUser)
                using (RegistryKey? pushKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications"))
                {
                    pushKey?.SetValue("ToastEnabled", disable ? 0 : 1, RegistryValueKind.DWord);
                }

                using (RegistryKey? notifKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings"))
                {
                    notifKey?.SetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", disable ? 0 : 1, RegistryValueKind.DWord);
                }

                if (disable)
                {
                    // Suppress Windows tips, suggestions, and "Finish setting up your device" popups
                    using (RegistryKey? cdmKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager"))
                    {
                        cdmKey?.SetValue("SubscribedContent-338389Enabled", 0, RegistryValueKind.DWord);
                        cdmKey?.SetValue("SubscribedContent-310093Enabled", 0, RegistryValueKind.DWord);
                        cdmKey?.SetValue("SoftLandingEnabled", 0, RegistryValueKind.DWord);
                    }

                    using (RegistryKey? scoobeKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement"))
                    {
                        scoobeKey?.SetValue("ScoobeSystemSettingEnabled", 0, RegistryValueKind.DWord);
                    }
                }
            }
            catch { }
        }

        public static void SetExternalBrowserDownloadsBlocked(bool block)
        {
            string[] policyPaths = new[]
            {
                @"Software\Policies\Google\Chrome",
                @"Software\Policies\Microsoft\Edge"
            };

            foreach (string path in policyPaths)
            {
                try
                {
                    using (RegistryKey? key = Registry.CurrentUser.CreateSubKey(path))
                    {
                        if (key == null) continue;
                        if (block)
                        {
                            // 3 = Block all downloads in Chrome & Edge
                            key.SetValue("DownloadRestrictions", 3, RegistryValueKind.DWord);
                            key.SetValue("AllowFileSelectionDialogs", 0, RegistryValueKind.DWord);
                        }
                        else
                        {
                            key.DeleteValue("DownloadRestrictions", false);
                            key.DeleteValue("AllowFileSelectionDialogs", false);
                        }
                    }
                }
                catch { }
            }
        }

        public static void ClearGuestDownloadsFolder()
        {
            // Safety guard: NEVER clear the Administrator (CORP) Downloads folder!
            if (IsAdminUserLoggedOn()) return;

            try
            {
                string downloadsDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads");

                if (!Directory.Exists(downloadsDir)) return;

                foreach (string file in Directory.GetFiles(downloadsDir))
                {
                    try { File.Delete(file); } catch { }
                }

                foreach (string dir in Directory.GetDirectories(downloadsDir))
                {
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Stops OneDrive auto-start, scheduled update tasks, and Windows Error Reporting UI for KioskUser.
        /// Never modifies Administrator (CORP) accounts.
        /// </summary>
        public static void DisableOneDriveAndErrorPopupsForKioskUser()
        {
            if (IsAdminUserLoggedOn()) return;

            // 1. Remove OneDrive & OneDriveSetup from HKCU Run / RunOnce so it never launches at login
            string[] runKeyPaths = new[]
            {
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Microsoft\Windows\CurrentVersion\RunOnce"
            };

            foreach (string runPath in runKeyPaths)
            {
                try
                {
                    using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(runPath, writable: true))
                    {
                        if (key == null) continue;
                        foreach (string valueName in key.GetValueNames())
                        {
                            if (valueName.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                try { key.DeleteValue(valueName, false); } catch { }
                            }
                        }
                    }
                }
                catch { }
            }

            // 2. Disable personal OneDrive sync prompts & Windows Error Reporting modal UI for KioskUser
            try
            {
                using (RegistryKey? odKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\OneDrive"))
                {
                    odKey?.SetValue("DisablePersonalSync", 1, RegistryValueKind.DWord);
                }
            }
            catch { }

            try
            {
                using (RegistryKey? werKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\Windows Error Reporting"))
                {
                    werKey?.SetValue("DontShowUI", 1, RegistryValueKind.DWord);
                    werKey?.SetValue("Disabled", 1, RegistryValueKind.DWord);
                }
            }
            catch { }

            // 3. Terminate any running OneDrive processes in KioskUser's session
            KillKioskOneDriveProcesses();

            // 4. Disable & delete KioskUser's per-user OneDrive scheduled update/reporting tasks asynchronously (once per session)
            if (Interlocked.Exchange(ref _oneDriveTasksCleaned, 1) == 0)
            {
                Task.Run(() => DisablePerUserOneDriveScheduledTasks());
            }
        }

        public static void KillKioskOneDriveProcesses()
        {
            if (IsAdminUserLoggedOn()) return;

            int currentSessionId = -1;
            try { currentSessionId = Process.GetCurrentProcess().SessionId; } catch { }

            string[] oneDriveProcs = new[] { "OneDrive", "OneDriveSetup", "OneDriveStandaloneUpdater" };
            foreach (string procName in oneDriveProcs)
            {
                try
                {
                    foreach (Process proc in Process.GetProcessesByName(procName))
                    {
                        try
                        {
                            if (!proc.HasExited && (currentSessionId < 0 || proc.SessionId == currentSessionId))
                            {
                                proc.Kill(entireProcessTree: true);
                            }
                        }
                        catch { }
                        finally
                        {
                            try { proc.Dispose(); } catch { }
                        }
                    }
                }
                catch { }
            }
        }

        private static void DisablePerUserOneDriveScheduledTasks()
        {
            try
            {
                var queryInfo = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = "/Query /FO CSV /NH",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                string output;
                using (var proc = Process.Start(queryInfo))
                {
                    if (proc == null) return;
                    output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(10000);
                }

                if (string.IsNullOrWhiteSpace(output)) return;

                var seenTasks = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var reader = new StringReader(output))
                {
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) < 0) continue;

                        // CSV first column is the task name wrapped in double quotes
                        int firstComma = line.IndexOf(',');
                        if (firstComma <= 0) continue;

                        string taskName = line.Substring(0, firstComma).Trim().Trim('"');
                        if (string.IsNullOrWhiteSpace(taskName)) continue;
                        if (taskName.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (!seenTasks.Add(taskName)) continue;

                        string escapedName = taskName.Replace("\"", "\\\"");
                        RunSchtasksSilent($"/Change /TN \"{escapedName}\" /DISABLE");
                        RunSchtasksSilent($"/Delete /TN \"{escapedName}\" /F");
                    }
                }
            }
            catch { }
        }

        private static void RunSchtasksSilent(string arguments)
        {
            try
            {
                using (var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    proc?.WaitForExit(5000);
                }
            }
            catch { }
        }
    }
}
