using System;
using System.IO;
using System.Security.Principal;
using Microsoft.Win32;

namespace KioskBiz.Services
{
    public class DriveSecurityHelper
    {
        private const string ExplorerPoliciesKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        private const string Comdlg32PoliciesKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Comdlg32";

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
    }
}
