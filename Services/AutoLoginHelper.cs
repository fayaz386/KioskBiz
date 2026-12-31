using System;
using System.Diagnostics;
using System.IO;
using System.Text;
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

        private static string EscapePsSingleQuoted(string value)
        {
            return (value ?? string.Empty).Replace("'", "''");
        }

        private static bool RunElevatedPowerShell(string scriptBody, out string errorMessage)
        {
            errorMessage = string.Empty;
            string errFile = Path.Combine(Path.GetTempPath(), $"KioskBizPsErr_{Guid.NewGuid():N}.txt");
            try
            {
                string escapedErrFile = EscapePsSingleQuoted(errFile);
                string wrappedScript = $@"
$ErrorActionPreference = 'Stop'
try {{
{scriptBody}
    exit 0
}} catch {{
    $_.Exception.Message | Out-File -FilePath '{escapedErrFile}' -Encoding utf8
    exit 1
}}";

                string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrappedScript));
                bool isElevated = DriveSecurityHelper.IsAdminUserLoggedOn();

                var startInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encodedCommand}",
                    UseShellExecute = !isElevated,
                    CreateNoWindow = isElevated,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                if (!isElevated)
                {
                    startInfo.Verb = "runas";
                }

                using (var process = Process.Start(startInfo))
                {
                    if (process == null)
                    {
                        errorMessage = "Unable to start PowerShell.";
                        return false;
                    }

                    process.WaitForExit();
                    if (process.ExitCode == 0)
                    {
                        return true;
                    }

                    if (File.Exists(errFile))
                    {
                        errorMessage = File.ReadAllText(errFile).Trim();
                    }

                    if (string.IsNullOrWhiteSpace(errorMessage))
                    {
                        errorMessage = $"Operation failed with exit code {process.ExitCode}.";
                    }
                    return false;
                }
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            finally
            {
                try { if (File.Exists(errFile)) File.Delete(errFile); } catch { }
            }
        }

        public static bool CheckAutoLoginStatus(out string username)
        {
            username = string.Empty;
            try
            {
                using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(WinLogonKey))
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

            if (string.IsNullOrWhiteSpace(username))
            {
                errorMessage = "Username cannot be blank.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(password))
            {
                errorMessage = "KioskUser password cannot be blank. Please set a non-blank password.";
                return false;
            }

            string targetExe = GetTargetExePath();
            string machineName = Environment.MachineName;

            // 1. Create Startup Shortcut for target user automatically
            CreateStartupShortcutForUser(username, targetExe, out _);

            // 2. Sync Windows user password + PasswordNeverExpires + write Winlogon & Auto-Run registry keys
            string safeUser = EscapePsSingleQuoted(username);
            string safePass = EscapePsSingleQuoted(password);
            string safeDomain = EscapePsSingleQuoted(machineName);
            string safeExe = EscapePsSingleQuoted(targetExe);

            string script = $@"
    $user = '{safeUser}'
    $pass = '{safePass}'
    $domain = '{safeDomain}'
    $exe = '{safeExe}'

    $userExists = $false
    try {{ $userExists = [bool](Get-LocalUser -Name $user -ErrorAction SilentlyContinue) }} catch {{ }}
    if (-not $userExists) {{
        try {{ $userExists = [ADSI]::Exists(""WinNT://./$user,user"") }} catch {{ $userExists = $false }}
    }}

    if ($userExists) {{
        $u = [ADSI]""WinNT://./$user,user""
        $u.SetPassword($pass)
        $u.UserFlags.Value = ($u.UserFlags.Value -bor 0x10000 -bor 0x40)
        $u.PasswordExpired = 0
        $u.SetInfo()
    }}

    $wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    Set-ItemProperty -Path $wl -Name 'AutoAdminLogon' -Value '1' -Type String
    Set-ItemProperty -Path $wl -Name 'DefaultUserName' -Value $user -Type String
    Set-ItemProperty -Path $wl -Name 'DefaultPassword' -Value $pass -Type String
    Set-ItemProperty -Path $wl -Name 'DefaultDomainName' -Value $domain -Type String
    Set-ItemProperty -Path $wl -Name 'ForceAutoLogon' -Value '1' -Type String

    $pl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device'
    if (Test-Path $pl) {{
        Set-ItemProperty -Path $pl -Name 'DevicePasswordLessBuildVersion' -Value 0 -Type DWord
    }}

    $pwr = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Power'
    if (Test-Path $pwr) {{
        Set-ItemProperty -Path $pwr -Name 'HiberbootEnabled' -Value 0 -Type DWord
    }}

    $run = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
    Set-ItemProperty -Path $run -Name 'KioskBiz' -Value ""`""$exe`"""" -Type String

    # Suppress Windows Hard Error modal dialogs (e.g. 'Bad Image 0xc000012f', 'System Error') on unattended kiosks
    $winCtrl = 'HKLM:\SYSTEM\CurrentControlSet\Control\Windows'
    if (Test-Path $winCtrl) {{
        Set-ItemProperty -Path $winCtrl -Name 'ErrorMode' -Value 2 -Type DWord
    }}

    $wer = 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting'
    if (-not (Test-Path $wer)) {{ New-Item -Path $wer -Force | Out-Null }}
    Set-ItemProperty -Path $wer -Name 'DontShowUI' -Value 1 -Type DWord

    # Grant KioskUser / Built-in Users Modify access to KioskBiz app folder & ProgramData\KioskBiz
    # so 1-click Portal auto-updates and Admin Settings saves always succeed under KioskUser
    try {{
        $appDir = Split-Path -Parent $exe
        if ($appDir -and (Test-Path $appDir)) {{
            & icacls.exe $appDir /grant '*S-1-5-32-545:(OI)(CI)M' /T /C /Q | Out-Null
        }}
        $progData = 'C:\ProgramData\KioskBiz'
        if (-not (Test-Path $progData)) {{ New-Item -ItemType Directory -Path $progData -Force | Out-Null }}
        & icacls.exe $progData /grant '*S-1-5-32-545:(OI)(CI)M' /T /C /Q | Out-Null
    }} catch {{ }}

    # Disable OneDrive scheduled tasks belonging to the KioskUser account (leaves Admin/CORP intact)
    try {{
        Get-ScheduledTask -TaskName '*OneDrive*' -ErrorAction SilentlyContinue | Where-Object {{
            $_.Principal.UserId -like ""*$user*""
        }} | Disable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null
    }} catch {{ }}
";

            return RunElevatedPowerShell(script, out errorMessage);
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
                using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(WinLogonKey, true))
                {
                    if (key != null)
                    {
                        key.SetValue("AutoAdminLogon", "0", RegistryValueKind.String);
                        key.SetValue("DefaultPassword", "", RegistryValueKind.String);
                        key.SetValue("ForceAutoLogon", "0", RegistryValueKind.String);
                    }
                }
                using (RegistryKey? runKey = Registry.LocalMachine.OpenSubKey(RunKey, true))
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
                return DisableAutoLoginElevated(out errorMessage);
            }
        }

        private static bool DisableAutoLoginElevated(out string errorMessage)
        {
            string script = @"
    $wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    Set-ItemProperty -Path $wl -Name 'AutoAdminLogon' -Value '0' -Type String
    Set-ItemProperty -Path $wl -Name 'DefaultPassword' -Value '' -Type String
    Set-ItemProperty -Path $wl -Name 'ForceAutoLogon' -Value '0' -Type String

    $run = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
    Remove-ItemProperty -Path $run -Name 'KioskBiz' -ErrorAction SilentlyContinue
";
            return RunElevatedPowerShell(script, out errorMessage);
        }

        public static bool SetGlobalAutoRunRegistry(string exePath, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(RunKey, true))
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
                string safeExe = EscapePsSingleQuoted(exePath);
                string script = $@"
    $run = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
    Set-ItemProperty -Path $run -Name 'KioskBiz' -Value ""`""{safeExe}`"""" -Type String
";
                return RunElevatedPowerShell(script, out errorMessage);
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

                string psCommand = $"$WshShell = New-Object -ComObject WScript.Shell; $Shortcut = $WshShell.CreateShortcut('{EscapePsSingleQuoted(shortcutPath)}'); $Shortcut.TargetPath = '{EscapePsSingleQuoted(exePath)}'; $Shortcut.WorkingDirectory = '{EscapePsSingleQuoted(Path.GetDirectoryName(exePath) ?? string.Empty)}'; $Shortcut.Save()";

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

            if (string.IsNullOrWhiteSpace(username))
            {
                outputMessage = "Username cannot be blank.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(password))
            {
                outputMessage = "Password cannot be blank. Please enter a password for the KioskUser account.";
                return false;
            }

            string safeUser = EscapePsSingleQuoted(username);
            string safePass = EscapePsSingleQuoted(password);

            string script = $@"
    $user = '{safeUser}'
    $pass = '{safePass}'

    $userExists = $false
    try {{ $userExists = [bool](Get-LocalUser -Name $user -ErrorAction SilentlyContinue) }} catch {{ }}
    if (-not $userExists) {{
        try {{ $userExists = [ADSI]::Exists(""WinNT://./$user,user"") }} catch {{ $userExists = $false }}
    }}

    if (-not $userExists) {{
        $netOutput = & net.exe user $user $pass /add /comment:""Hotel Business Centre Kiosk Account"" /passwordchg:no /expires:never 2>&1
        if ($LASTEXITCODE -ne 0) {{
            throw ($netOutput -join "" `n"")
        }}
        & net.exe localgroup Users $user /add 2>&1 | Out-Null
    }}

    $u = [ADSI]""WinNT://./$user,user""
    $u.SetPassword($pass)
    $u.UserFlags.Value = ($u.UserFlags.Value -bor 0x10000 -bor 0x40)
    $u.PasswordExpired = 0
    $u.SetInfo()
";

            if (RunElevatedPowerShell(script, out string err))
            {
                outputMessage = $"Windows user account '{username}' created/configured with a non-expiring password.";
                return true;
            }

            outputMessage = err;
            return false;
        }

        public static bool UpdateWindowsUserPassword(string username, string password, out string outputMessage)
        {
            outputMessage = string.Empty;

            if (string.IsNullOrWhiteSpace(username))
            {
                outputMessage = "Username cannot be blank.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(password))
            {
                outputMessage = "Password cannot be blank. Please enter a non-blank password.";
                return false;
            }

            string safeUser = EscapePsSingleQuoted(username);
            string safePass = EscapePsSingleQuoted(password);

            string script = $@"
    $user = '{safeUser}'
    $pass = '{safePass}'

    $userExists = $false
    try {{ $userExists = [bool](Get-LocalUser -Name $user -ErrorAction SilentlyContinue) }} catch {{ }}
    if (-not $userExists) {{
        try {{ $userExists = [ADSI]::Exists(""WinNT://./$user,user"") }} catch {{ $userExists = $false }}
    }}

    if (-not $userExists) {{
        throw ""Windows account '$user' does not exist yet. Click 'Create Windows KioskUser Account' first.""
    }}

    $u = [ADSI]""WinNT://./$user,user""
    $u.SetPassword($pass)
    $u.UserFlags.Value = ($u.UserFlags.Value -bor 0x10000 -bor 0x40)
    $u.PasswordExpired = 0
    $u.SetInfo()

    $wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    $curUser = (Get-ItemProperty -Path $wl -Name 'DefaultUserName' -ErrorAction SilentlyContinue).DefaultUserName
    if ($curUser -and $curUser.Equals($user, [System.StringComparison]::OrdinalIgnoreCase)) {{
        Set-ItemProperty -Path $wl -Name 'DefaultPassword' -Value $pass -Type String
    }}
";

            if (RunElevatedPowerShell(script, out string err))
            {
                outputMessage = $"Password updated for Windows account '{username}'. Password is set to NEVER expire and Auto-Login was synced.";
                return true;
            }

            outputMessage = err;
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
            string escapedPassword = (password ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");

            return $@"Windows Registry Editor Version 5.00

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon]
""AutoAdminLogon""=""1""
""DefaultUserName""=""{username}""
""DefaultPassword""=""{escapedPassword}""
""DefaultDomainName""=""{domain}""
""ForceAutoLogon""=""1""

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device]
""DevicePasswordLessBuildVersion""=dword:00000000

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run]
""KioskBiz""=""\""{escapedExePath}\""""

[HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Windows]
""ErrorMode""=dword:00000002

[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\Windows Error Reporting]
""DontShowUI""=dword:00000001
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
