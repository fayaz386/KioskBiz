using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace KioskBiz.Services
{
    public class AutoLoginHelper
    {
        private const string WinLogonKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
        private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string PasswordLessKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device";
        private const string PowerPolicyKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Power";

        public static string GetTargetExePath()
        {
            string publishedPath = @"C:\KioskBiz\bin\Release\net8.0-windows\publish\KioskBiz.exe";
            if (File.Exists(publishedPath))
            {
                return publishedPath;
            }
            return Environment.ProcessPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "KioskBiz.exe");
        }

        public static bool CheckAutoLoginStatus(out string username)
        {
            username = string.Empty;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(WinLogonKey))
                {
                    if (key != null)
                    {
                        string autoLogon = key.GetValue("AutoAdminLogon")?.ToString() ?? string.Empty;
                        username = key.GetValue("DefaultUserName")?.ToString() ?? string.Empty;
                        return autoLogon == "1";
                    }
                }
            }
            catch
            {
                // Access to HKLM requires elevated admin rights
            }
            return false;
        }

        public static bool ApplyAutoLoginDirect(string username, string password, out string errorMessage)
        {
            errorMessage = string.Empty;

            string targetExe = GetTargetExePath();
            string machineName = Environment.MachineName;

            // 1. Create Startup Shortcut for target user automatically
            CreateStartupShortcutForUser(username, targetExe, out _);

            // 2. Try direct HKLM Registry Write first
            try
            {
                using (RegistryKey pwdLessKey = Registry.LocalMachine.OpenSubKey(PasswordLessKey, true))
                {
                    if (pwdLessKey != null)
                    {
                        pwdLessKey.SetValue("DevicePasswordLessBuildVersion", 0, RegistryValueKind.DWord);
                    }
                }

                using (RegistryKey powerKey = Registry.LocalMachine.OpenSubKey(PowerPolicyKey, true))
                {
                    if (powerKey != null)
                    {
                        powerKey.SetValue("HiberbootEnabled", 0, RegistryValueKind.DWord);
                    }
                }

                using (RegistryKey runKey = Registry.LocalMachine.OpenSubKey(RunKey, true))
                {
                    if (runKey != null)
                    {
                        runKey.SetValue("KioskBiz", $"\"{targetExe}\"", RegistryValueKind.String);
                    }
                }

                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(WinLogonKey, true))
                {
                    if (key != null)
                    {
                        key.SetValue("AutoAdminLogon", "1", RegistryValueKind.String);
                        key.SetValue("DefaultUserName", username, RegistryValueKind.String);
                        key.SetValue("DefaultPassword", password ?? "", RegistryValueKind.String);
                        key.SetValue("DefaultDomainName", machineName, RegistryValueKind.String);
                        key.SetValue("ForceAutoLogon", "1", RegistryValueKind.String);
                        return true;
                    }
                }
            }
            catch
            {
                // Direct write blocked by UAC/SecurityException; fallback to elevated cmd reg add
                return ApplyAutoLoginElevated(username, password, out errorMessage);
            }

            return ApplyAutoLoginElevated(username, password, out errorMessage);
        }

        private static bool ApplyAutoLoginElevated(string username, string password, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                string targetExe = GetTargetExePath();
                string machineName = Environment.MachineName;
                string safeExe = targetExe.Replace("\"", "");
                string safePass = (password ?? "").Replace("\"", "\\\"");

                // Sync Windows account password if provided
                string syncUserCmd = string.IsNullOrWhiteSpace(safePass)
                    ? $"net user \"{username}\" \"\""
                    : $"net user \"{username}\" \"{safePass}\"";

                string cmdArgs = $"/c {syncUserCmd} & " +
                                 $"reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v AutoAdminLogon /t REG_SZ /d 1 /f & " +
                                 $"reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v DefaultUserName /t REG_SZ /d \"{username}\" /f & " +
                                 $"reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v DefaultPassword /t REG_SZ /d \"{safePass}\" /f & " +
                                 $"reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v DefaultDomainName /t REG_SZ /d \"{machineName}\" /f & " +
                                 $"reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v ForceAutoLogon /t REG_SZ /d 1 /f & " +
                                 $"reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\PasswordLess\\Device\" /v DevicePasswordLessBuildVersion /t REG_DWORD /d 0 /f & " +
                                 $"reg add \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Power\" /v HiberbootEnabled /t REG_DWORD /d 0 /f & " +
                                 $"reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run\" /v KioskBiz /t REG_SZ /d \"\"\"{safeExe}\"\"\" /f";

                var startInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = cmdArgs,
                    Verb = "runas",
                    UseShellExecute = true
                };

                using (var process = Process.Start(startInfo))
                {
                    process?.WaitForExit();
                    return true;
                }
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
            }
            return false;
        }

        public static bool DisableAutoLoginDirect(out string errorMessage)
        {
            return ForceBreakAutoLoginNow(out errorMessage);
        }

        public static bool ForceBreakAutoLoginNow(out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(WinLogonKey, true))
                {
                    if (key != null)
                    {
                        key.SetValue("AutoAdminLogon", "0", RegistryValueKind.String);
                        key.SetValue("DefaultPassword", "", RegistryValueKind.String);
                        key.SetValue("ForceAutoLogon", "0", RegistryValueKind.String);
                    }
                }
                using (RegistryKey runKey = Registry.LocalMachine.OpenSubKey(RunKey, true))
                {
                    if (runKey != null)
                    {
                        runKey.DeleteValue("KioskBiz", false);
                    }
                }
                return true;
            }
            catch
            {
                // Catch all SecurityExceptions / UnauthorizedAccessExceptions and use elevated CMD
                return DisableAutoLoginElevated(out errorMessage);
            }
        }

        private static bool DisableAutoLoginElevated(out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v AutoAdminLogon /t REG_SZ /d 0 /f & reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v ForceAutoLogon /t REG_SZ /d 0 /f & reg delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run\" /v KioskBiz /f >nul 2>&1 & exit /b 0",
                    Verb = "runas",
                    UseShellExecute = true
                };

                using (var process = Process.Start(startInfo))
                {
                    process?.WaitForExit();
                    return true;
                }
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
            }
            return false;
        }

        public static bool SetGlobalAutoRunRegistry(string exePath, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(RunKey, true))
                {
                    if (key != null)
                    {
                        key.SetValue("KioskBiz", $"\"{exePath}\"", RegistryValueKind.String);
                        return true;
                    }
                }
            }
            catch
            {
                // Fallback to elevated cmd
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c reg add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run\" /v KioskBiz /t REG_SZ /d \"\"\"{exePath}\"\"\" /f",
                        Verb = "runas",
                        UseShellExecute = true
                    };
                    using (var p = Process.Start(startInfo))
                    {
                        p?.WaitForExit();
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        public static bool CreateStartupShortcutForUser(string username, string exePath, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                string startupFolder;
                if (username.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase))
                {
                    startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                }
                else
                {
                    startupFolder = $@"C:\Users\{username}\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup";
                }

                if (!Directory.Exists(startupFolder))
                {
                    Directory.CreateDirectory(startupFolder);
                }

                string shortcutPath = Path.Combine(startupFolder, "KioskBiz.lnk");

                string psCommand = $"$WshShell = New-Object -ComObject WScript.Shell; $Shortcut = $WshShell.CreateShortcut('{shortcutPath}'); $Shortcut.TargetPath = '{exePath}'; $Shortcut.WorkingDirectory = '{Path.GetDirectoryName(exePath)}'; $Shortcut.Save()";

                var startInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCommand}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var process = Process.Start(startInfo))
                {
                    process?.WaitForExit();
                    if (File.Exists(shortcutPath))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
            }
            return false;
        }

        public static bool CreateWindowsUserAccount(string username, string password, out string outputMessage)
        {
            outputMessage = string.Empty;
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "net.exe",
                    Arguments = $"user \"{username}\" \"{password}\" /add /comment:\"Hotel Business Centre Kiosk Account\"",
                    Verb = "runas",
                    UseShellExecute = true
                };

                using (var process = Process.Start(startInfo))
                {
                    process?.WaitForExit();
                    if (process == null || process.ExitCode == 0)
                    {
                        outputMessage = $"Windows user account '{username}' created successfully.";
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                outputMessage = ex.Message;
            }
            return false;
        }

        public static string GenerateAutoLoginRegScript(string username, string password, string exePath = "", string domain = "")
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                exePath = GetTargetExePath();
            }
            if (string.IsNullOrWhiteSpace(domain))
            {
                domain = Environment.MachineName;
            }

            string escapedExePath = exePath.Replace("\\", "\\\\");

            return $@"Windows Registry Editor Version 5.00

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon]
""AutoAdminLogon""=""1""
""DefaultUserName""=""{username}""
""DefaultPassword""=""{password}""
""DefaultDomainName""=""{domain}""
""ForceAutoLogon""=""1""

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device]
""DevicePasswordLessBuildVersion""=dword:00000000

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run]
""KioskBiz""=""\""{escapedExePath}\""""
";
        }

        public static string GenerateDisableAutoLoginRegScript()
        {
            return $@"Windows Registry Editor Version 5.00

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon]
""AutoAdminLogon""=""0""
""DefaultPassword""=""""
""ForceAutoLogon""=""0""

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run]
""KioskBiz""=-
";
        }

        public static string ExportScriptToTempFile(string scriptContent, string extension = ".reg")
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"KioskAutoLogin_{Guid.NewGuid():N}{extension}");
            File.WriteAllText(tempFile, scriptContent);
            return tempFile;
        }
    }
}
