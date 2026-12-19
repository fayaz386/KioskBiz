using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using KioskBiz.Models;

namespace KioskBiz.Services
{
    public class ConfigService
    {
        private static readonly string ConfigFileName = "kiosk_config.json";
        private static readonly string CommonAppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), 
            "KioskBiz");
        private static readonly string LocalAppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KioskBiz");

        private string GetGlobalConfigPath() => Path.Combine(CommonAppDataDir, ConfigFileName);
        private string GetLocalUserConfigPath() => Path.Combine(LocalAppDataDir, ConfigFileName);
        private string GetBaseDirConfigPath() => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigFileName);

        private void EnsureGlobalDirWritableByAllUsers()
        {
            try
            {
                if (!Directory.Exists(CommonAppDataDir))
                {
                    Directory.CreateDirectory(CommonAppDataDir);
                }

                // When running with Administrator privileges, grant built-in Users (SID S-1-5-32-545)
                // Modify permissions on C:\ProgramData\KioskBiz AND the KioskBiz app folder so KioskUser
                // can save Admin Settings and apply 1-click Portal auto-updates cleanly.
                if (DriveSecurityHelper.IsAdminUserLoggedOn())
                {
                    GrantUsersModifyPermission(CommonAppDataDir);
                    string appBaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
                    if (!string.IsNullOrWhiteSpace(appBaseDir) && Directory.Exists(appBaseDir))
                    {
                        GrantUsersModifyPermission(appBaseDir);
                    }
                }
            }
            catch { }
        }

        private static void GrantUsersModifyPermission(string folderPath)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "icacls.exe",
                    Arguments = $"\"{folderPath}\" /grant *S-1-5-32-545:(OI)(CI)M /T /C /Q",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(4000);
            }
            catch { }
        }

        public AppSettings LoadConfig()
        {
            EnsureGlobalDirWritableByAllUsers();

            // Check all candidate config locations and pick the most recently modified valid file.
            // This ensures updates saved by either CORP (ProgramData) or KioskUser (ProgramData / LocalAppData) are always honored.
            var candidates = new List<string>
            {
                GetGlobalConfigPath(),
                GetLocalUserConfigPath(),
                GetBaseDirConfigPath()
            }
            .Where(File.Exists)
            .OrderByDescending(p =>
            {
                try { return File.GetLastWriteTimeUtc(p); }
                catch { return DateTime.MinValue; }
            })
            .ToList();

            foreach (string path in candidates)
            {
                try
                {
                    string json = File.ReadAllText(path);
                    var settings = JsonSerializer.Deserialize<AppSettings>(json);
                    if (settings != null)
                    {
                        EnsureDefaultApps(settings);
                        return settings;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Error loading config from '{path}': {ex.Message}");
                }
            }

            var defaultSettings = new AppSettings();
            EnsureDefaultApps(defaultSettings);
            SaveConfig(defaultSettings);
            return defaultSettings;
        }

        public bool SaveConfig(AppSettings settings)
        {
            return SaveConfig(settings, out _);
        }

        public bool SaveConfig(AppSettings settings, out string errorMessage)
        {
            errorMessage = string.Empty;
            var options = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(settings, options);

            bool savedGlobal = false;
            bool savedLocal = false;
            var errors = new List<string>();

            // 1. Try primary global ProgramData path (shared across CORP & KioskUser)
            try
            {
                EnsureGlobalDirWritableByAllUsers();
                if (!Directory.Exists(CommonAppDataDir))
                {
                    Directory.CreateDirectory(CommonAppDataDir);
                }
                File.WriteAllText(GetGlobalConfigPath(), json);
                savedGlobal = true;
            }
            catch (Exception ex)
            {
                errors.Add($"ProgramData: {ex.Message}");
                Debug.WriteLine($"Error saving global config: {ex.Message}");
            }

            // 2. Always sync to current user's LocalAppData as writable fallback (always writable by KioskUser!)
            try
            {
                if (!Directory.Exists(LocalAppDataDir))
                {
                    Directory.CreateDirectory(LocalAppDataDir);
                }
                File.WriteAllText(GetLocalUserConfigPath(), json);
                savedLocal = true;
            }
            catch (Exception ex)
            {
                errors.Add($"LocalAppData: {ex.Message}");
                Debug.WriteLine($"Error saving local user config: {ex.Message}");
            }

            // 3. Best-effort sync to BaseDirectory if writable
            try
            {
                string baseConfigPath = GetBaseDirConfigPath();
                if (!baseConfigPath.Equals(GetGlobalConfigPath(), StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(baseConfigPath, json);
                }
            }
            catch { }

            if (!savedGlobal && !savedLocal)
            {
                errorMessage = string.Join("\n", errors);
                return false;
            }

            return true;
        }

        public List<AllowedApp> AutoDetectInstalledApps()
        {
            var detectedList = new List<AllowedApp>();

            var candidateApps = new List<(string Name, string ExePath, string Category)>
            {
                ("LibreOffice Writer", @"C:\Program Files\LibreOffice\program\swriter.exe", "Office & Documents"),
                ("LibreOffice Calc", @"C:\Program Files\LibreOffice\program\scalc.exe", "Office & Documents"),
                ("LibreOffice Impress", @"C:\Program Files\LibreOffice\program\simpress.exe", "Office & Documents"),
                ("Microsoft Word", @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE", "Office & Documents"),
                ("Microsoft Excel", @"C:\Program Files\Microsoft Office\root\Office16\EXCEL.EXE", "Office & Documents"),
                ("Adobe Acrobat Reader", @"C:\Program Files\Adobe\Acrobat Reader DC\Reader\AcroRd32.exe", "Office & Documents"),
                ("Adobe Acrobat", @"C:\Program Files\Adobe\Acrobat DC\Acrobat\Acrobat.exe", "Office & Documents"),
                ("Solitaire", "https://worldofsolitaire.com/", "Games"),
                ("Minesweeper", "https://minesweeperonline.com/", "Games"),
                ("Sudoku", "https://sudoku.com/", "Games"),
                ("Text Editor (Notepad)", @"C:\Windows\System32\notepad.exe", "Utilities"),
                ("Paint", @"C:\Windows\System32\mspaint.exe", "Utilities"),
                ("Calculator", @"C:\Windows\System32\calc.exe", "Utilities")
            };

            foreach (var cand in candidateApps)
            {
                bool isUri = cand.ExePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            cand.ExePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                            cand.ExePath.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ||
                            cand.ExePath.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);

                if (isUri || File.Exists(cand.ExePath))
                {
                    detectedList.Add(new AllowedApp
                    {
                        Name = cand.Name,
                        ExecutablePath = cand.ExePath,
                        Category = cand.Category,
                        IsEnabled = true
                    });
                }
            }

            return detectedList;
        }

        private void EnsureDefaultApps(AppSettings settings)
        {
            if (settings.AllowedApps == null)
            {
                settings.AllowedApps = new List<AllowedApp>();
            }

            // Always update Solitaire and Minesweeper to clean, direct HTML5 web game portals (bypasses Captchas & Windows Store popups)
            foreach (var app in settings.AllowedApps)
            {
                if (app.Name.Contains("Solitaire", StringComparison.OrdinalIgnoreCase) || 
                    app.ExecutablePath.Contains("google.com/search?q=solitaire", StringComparison.OrdinalIgnoreCase) ||
                    app.ExecutablePath.Contains("ms-solitaire", StringComparison.OrdinalIgnoreCase))
                {
                    app.ExecutablePath = "https://worldofsolitaire.com/";
                    app.Name = "Solitaire";
                }
                else if (app.Name.Contains("Minesweeper", StringComparison.OrdinalIgnoreCase) || 
                         app.ExecutablePath.Contains("google.com/search?q=minesweeper", StringComparison.OrdinalIgnoreCase) ||
                         app.ExecutablePath.Contains("ms-minesweeper", StringComparison.OrdinalIgnoreCase))
                {
                    app.ExecutablePath = "https://minesweeperonline.com/";
                    app.Name = "Minesweeper";
                }
            }

            if (!settings.AllowedApps.Any(a => a.Name.Equals("Solitaire", StringComparison.OrdinalIgnoreCase)))
            {
                settings.AllowedApps.Add(new AllowedApp
                {
                    Name = "Solitaire",
                    ExecutablePath = "https://worldofsolitaire.com/",
                    Category = "Games",
                    IsEnabled = true
                });
            }

            if (!settings.AllowedApps.Any(a => a.Name.Equals("Minesweeper", StringComparison.OrdinalIgnoreCase)))
            {
                settings.AllowedApps.Add(new AllowedApp
                {
                    Name = "Minesweeper",
                    ExecutablePath = "https://minesweeperonline.com/",
                    Category = "Games",
                    IsEnabled = true
                });
            }
        }
    }
}
