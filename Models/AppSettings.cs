using System;
using System.Collections.Generic;

namespace KioskBiz.Models
{
    public class AllowedApp
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;
        public string ExecutablePath { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
        public string IconPath { get; set; } = string.Empty;
        public string Category { get; set; } = "General";
        public bool IsEnabled { get; set; } = true;

        [System.Text.Json.Serialization.JsonIgnore]
        public string CategoryIcon => (Category ?? string.Empty).ToLowerInvariant() switch
        {
            var c when c.Contains("game") => "🎮",
            var c when c.Contains("office") || c.Contains("document") => "📄",
            var c when c.Contains("browser") || c.Contains("web") => "🌐",
            var c when c.Contains("utility") || c.Contains("tool") => "⚙️",
            _ => "💻"
        };
    }

    public class AppSettings
    {
        public string AdminPassword { get; set; } = "admin123";
        public string KioskId { get; set; } = Guid.NewGuid().ToString("N");
        public string KioskDisplayName { get; set; } = Environment.MachineName;
        public string CentralServerUrl { get; set; } = "http://localhost:5050";
        public string CentralApiKey { get; set; } = "kioskbiz-secret-2026";
        public bool CentralSyncEnabled { get; set; } = true;
        public bool AllowRemoteLiveView { get; set; } = true;
        public int SyncIntervalMinutes { get; set; } = 30; // Default: check in & update screen every 30 minutes
        public string HotelName { get; set; } = "Holiday Inn & Suites Mississauga West - Meadowvale";
        public string LogoImagePath { get; set; } = "Assets/hotel_logo.png";
        public bool LockdownModeEnabled { get; set; } = false; // Dev mode defaults to false so it won't trap keys on dev machine
        public bool BlockUsbStorage { get; set; } = false;
        public bool BlockBrowserDownloads { get; set; } = true;
        public bool BlockDriveAccess { get; set; } = true;
        public string DesignatedPrinterName { get; set; } = string.Empty;
        public bool ShowPrintDialog { get; set; } = true;
        public string HomePageUrl { get; set; } = "https://www.google.ca";
        public bool FilterEnabled { get; set; } = true;
        public bool BlockAdultContent { get; set; } = true;
        public List<string> BlockedDomains { get; set; } = new List<string>
        {
            "gambling.com",
            "casino.com",
            "poker.com",
            "bet365.com"
        };
        public List<string> BlockedKeywords { get; set; } = new List<string>
        {
            "xxx",
            "porn",
            "adult",
            "sex",
            "casino",
            "gambling",
            "torrent",
            "piratebay"
        };
        public int IdleTimeoutMinutes { get; set; } = 4;
        public bool EnableScreenSaver { get; set; } = true;
        public int IdleTimeoutSeconds { get; set; } = 240; // Default: 240 seconds (4 minutes)
        public bool AutoResetDownloads { get; set; } = true;
        public bool MaintenanceModeEnabled { get; set; } = false;
        public string MaintenanceMessage { get; set; } = "Maintenance Mode. Not currently available. Sorry for Inconvenience.";
        public string AutoLoginUsername { get; set; } = "KioskUser";
        public bool AutoLoginEnabled { get; set; } = false;
        public List<AllowedApp> AllowedApps { get; set; } = new List<AllowedApp>();
    }
}
