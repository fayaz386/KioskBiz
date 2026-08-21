using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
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

        private string GetConfigFilePath()
        {
            try
            {
                // Prioritize global ProgramData folder so all accounts (CORP & KioskUser) share exact settings
                if (!Directory.Exists(CommonAppDataDir))
                {
                    Directory.CreateDirectory(CommonAppDataDir);
                }
                return Path.Combine(CommonAppDataDir, ConfigFileName);
            }
            catch
            {
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigFileName);
            }
        }

        public AppSettings LoadConfig()
        {
            string configFilePath = GetConfigFilePath();
            try
            {
                if (File.Exists(configFilePath))
                {
                    string json = File.ReadAllText(configFilePath);
                    var settings = JsonSerializer.Deserialize<AppSettings>(json);
                    if (settings != null)
                    {
                        EnsureDefaultApps(settings);
                        return settings;
                    }
                }
                else
                {
                    // Legacy check in BaseDirectory or AppData
                    string baseConfigPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigFileName);
                    if (File.Exists(baseConfigPath))
                    {
                        string json = File.ReadAllText(baseConfigPath);
                        var settings = JsonSerializer.Deserialize<AppSettings>(json);
                        if (settings != null)
                        {
                            EnsureDefaultApps(settings);
                            SaveConfig(settings);
                            return settings;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading config: {ex.Message}");
            }

            var defaultSettings = new AppSettings();
            EnsureDefaultApps(defaultSettings);
            SaveConfig(defaultSettings);
            return defaultSettings;
        }

        public void SaveConfig(AppSettings settings)
        {
            string configFilePath = GetConfigFilePath();
            try
            {
                string dir = Path.GetDirectoryName(configFilePath) ?? CommonAppDataDir;
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(settings, options);
                
                // Write to ProgramData primary config file
                File.WriteAllText(configFilePath, json);

                // Sync to BaseDirectory config file as well
                string baseConfigPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigFileName);
                if (configFilePath != baseConfigPath)
                {
                    try { File.WriteAllText(baseConfigPath, json); } catch { }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error saving config: {ex.Message}");
            }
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
                ("Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Web Browsers"),
                ("Mozilla Firefox", @"C:\Program Files\Mozilla Firefox\firefox.exe", "Web Browsers"),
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
