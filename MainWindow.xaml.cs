using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using KioskBiz.Admin;
using KioskBiz.Models;
using KioskBiz.Services;
using KioskBiz.Views;

namespace KioskBiz
{
    public partial class MainWindow : Window
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        private static TimeSpan GetSystemIdleTime()
        {
            var lastInputInfo = new LASTINPUTINFO();
            lastInputInfo.cbSize = (uint)Marshal.SizeOf(lastInputInfo);
            if (GetLastInputInfo(ref lastInputInfo))
            {
                uint idleTicks = (uint)Environment.TickCount - lastInputInfo.dwTime;
                return TimeSpan.FromMilliseconds(idleTicks);
            }
            return TimeSpan.Zero;
        }

        private readonly ConfigService _configService = new ConfigService();
        private readonly KeyboardHook _keyboardHook = new KeyboardHook();
        private readonly ProcessSupervisor _processSupervisor = new ProcessSupervisor();
        private CentralManagementService? _centralService;
        private AppSettings _settings;
        private int _secretClickCount = 0;
        private DispatcherTimer? _idleTimer;
        private ScreenSaverWindow? _screenSaverWindow;
        private MaintenanceWindow? _maintenanceWindow;
        private bool _isSelfUpdating = false;
        private (string Version, string Sha256)? _pendingDeferredUpdate = null;
        private DateTime? _guestSessionStartedUtc = null;

        public MainWindow()
        {
            InitializeComponent();
            
            _settings = _configService.LoadConfig();

            // Register Keyboard Hook for Admin Hotkey & System Key Lockdown
            _keyboardHook.AdminHotkeyPressed += KeyboardHook_AdminHotkeyPressed;

            // Wire Control Events
            MainBrowserControl.ResetSessionRequested += (s, e) => ResetGuestSession("manual");
            MainBrowserControl.CurrentUrlChanged += (s, url) => _centralService?.UpdateCurrentUrl(url);
            MainBrowserControl.SiteVisited += (s, url) =>
            {
                EnsureGuestSessionStarted();
                _centralService?.RecordUsageEvent("site_visit", url, url);
            };
            MainBrowserControl.SiteBlocked += (s, info) =>
            {
                EnsureGuestSessionStarted();
                _centralService?.RecordUsageEvent("site_blocked", $"{info.Url} — {info.Reason}", info.Url);
            };
            MainBrowserControl.DownloadBlocked += (s, dlUri) =>
            {
                EnsureGuestSessionStarted();
                _centralService?.RecordUsageEvent("download_blocked", dlUri, dlUri);
            };
            MainBrowserControl.PrintRequested += (s, pageUrl) =>
            {
                EnsureGuestSessionStarted();
                _centralService?.RecordUsageEvent("print", string.IsNullOrWhiteSpace(pageUrl) ? "Printed page" : pageUrl, pageUrl);
            };
            MainAppLauncherControl.AppLaunched += (s, app) =>
            {
                if (app != null)
                {
                    EnsureGuestSessionStarted();
                    _centralService?.RecordUsageEvent("app_launch", app.Name, app.Category);
                }

                if (app != null && (app.ExecutablePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                    app.ExecutablePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    MainBrowserControl.NavigateToUrl(app.ExecutablePath);
                    TabBrowser.IsChecked = true;
                    MainBrowserControl.Visibility = Visibility.Visible;
                    MainAppLauncherControl.Visibility = Visibility.Collapsed;
                    _centralService?.UpdateKioskState("Web Browser", _screenSaverWindow != null);
                }
                else
                {
                    // Temporarily disable Topmost so launched application shows in front
                    Topmost = false;
                }
            };

            // Start Central Management Sync Service
            _centralService = new CentralManagementService(_settings);
            _centralService.RemoteCommandReceived += CentralService_RemoteCommandReceived;
            _centralService.RemoteNavigateRequested += CentralService_RemoteNavigateRequested;
            _centralService.RemoteConfigReceived += CentralService_RemoteConfigReceived;
            _centralService.RemoteSelfUpdateRequested += CentralService_RemoteSelfUpdateRequested;
            _centralService.Start(_settings);

            ApplyConfiguration();
            StartIdleTimer();
        }

        private void StartIdleTimer()
        {
            _idleTimer = new DispatcherTimer();
            _idleTimer.Interval = TimeSpan.FromSeconds(2);
            _idleTimer.Tick += IdleTimer_Tick;
            _idleTimer.Start();
        }

        private void IdleTimer_Tick(object? sender, EventArgs e)
        {
            // If a Portal app update was deferred because a guest was active, trigger it automatically once idle >= 60s
            if (_pendingDeferredUpdate.HasValue && !_isSelfUpdating && !IsGuestActivelyUsingKiosk())
            {
                var pending = _pendingDeferredUpdate.Value;
                _pendingDeferredUpdate = null;
                _ = ExecuteSelfUpdateAsync(pending);
                return;
            }

            if (!_settings.EnableScreenSaver) return;
            if (_screenSaverWindow != null || _maintenanceWindow != null || _isSelfUpdating) return;

            // Do not display screensaver if Admin account is currently logged on
            if (DriveSecurityHelper.IsAdminUserLoggedOn()) return;

            int timeoutSec = _settings.IdleTimeoutSeconds > 0 ? _settings.IdleTimeoutSeconds : 240;
            double currentIdleSec = GetSystemIdleTime().TotalSeconds;

            if (currentIdleSec >= timeoutSec)
            {
                ShowScreenSaver();
            }
        }

        private void EnsureGuestSessionStarted()
        {
            if (!_guestSessionStartedUtc.HasValue)
            {
                _guestSessionStartedUtc = DateTime.UtcNow;
                _centralService?.RecordUsageEvent("session_start", "Guest started using kiosk");
            }
        }

        private void ShowScreenSaver()
        {
            if (_screenSaverWindow != null) return;

            // 1. Reset guest session (closes open apps & clears browser session)
            ResetGuestSession("idle_timeout");

            // 2. Open branded full-screen screensaver
            _screenSaverWindow = new ScreenSaverWindow(_settings)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };

            _screenSaverWindow.DismissRequested += (s, e) =>
            {
                _screenSaverWindow = null;
                EnsureGuestSessionStarted();
                _centralService?.UpdateKioskState(TabApps.IsChecked == true ? "Applications" : "Web Browser", false);
                Activate();
                Focus();
            };

            _centralService?.UpdateKioskState("Screensaver", true);
            _screenSaverWindow.Show();
        }

        private void ApplyConfiguration(bool navigateHome = true)
        {
            // Apply Hotel Branding & Logo
            TxtHotelName.Text = string.IsNullOrWhiteSpace(_settings.HotelName) 
                ? "Holiday Inn & Suites Mississauga West - Meadowvale" 
                : _settings.HotelName;

            try
            {
                string logoPath = _settings.LogoImagePath;
                if (!System.IO.Path.IsPathRooted(logoPath))
                {
                    logoPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, logoPath);
                }

                if (System.IO.File.Exists(logoPath))
                {
                    var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(logoPath, UriKind.Absolute);
                    bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bitmap.EndInit();

                    ImgHotelLogo.Source = bitmap;
                    ImgHotelLogo.Visibility = Visibility.Visible;
                    TxtDefaultLogoIcon.Visibility = Visibility.Collapsed;
                }
                else
                {
                    ImgHotelLogo.Visibility = Visibility.Collapsed;
                    TxtDefaultLogoIcon.Visibility = Visibility.Visible;
                }
            }
            catch
            {
                ImgHotelLogo.Visibility = Visibility.Collapsed;
                TxtDefaultLogoIcon.Visibility = Visibility.Visible;
            }

            // Apply Browser Settings
            MainBrowserControl.ApplySettings(_settings, navigateHome);

            // Apply Allowed Apps to Launcher
            _processSupervisor.SetDriveBlockActive(_settings.BlockDriveAccess);
            MainAppLauncherControl.LoadApps(_settings.AllowedApps, _processSupervisor);

            // Apply Lockdown Mode Window State & Taskbar Visibility based on User Role
            bool isAdmin = DriveSecurityHelper.IsAdminUserLoggedOn();

            if (isAdmin)
            {
                // Admin account (CORP): ALWAYS keep Taskbar visible and unlock restrictions so Admin can configure PC freely!
                WindowStyle = WindowStyle.SingleBorderWindow;
                WindowState = WindowState.Normal;
                ResizeMode = ResizeMode.CanResize;
                Topmost = false;
                ShowInTaskbar = true;
                _keyboardHook.EnableLockdown(false);
                TaskbarSecurityHelper.SetTaskbarVisible(true);
                _processSupervisor.SetLockdownActive(false);
                _processSupervisor.SetDriveBlockActive(false);
                DriveSecurityHelper.SetDriveAccessBlocked(false, out _);
                DriveSecurityHelper.SetExternalBrowserDownloadsBlocked(false);
            }
            else if (_settings.LockdownModeEnabled)
            {
                // KioskUser account: Enforce full kiosk lockdown, hide taskbar, suppress Windows notifications/OneDrive/error popups, and block Save As / downloads
                WindowStyle = WindowStyle.None;
                WindowState = WindowState.Maximized;
                ResizeMode = ResizeMode.NoResize;
                Topmost = true;
                ShowInTaskbar = false;
                _keyboardHook.EnableLockdown(true);
                TaskbarSecurityHelper.SetTaskbarVisible(false);
                DriveSecurityHelper.SetWindowsNotificationsDisabled(true);
                DriveSecurityHelper.DisableOneDriveAndErrorPopupsForKioskUser();
                DriveSecurityHelper.SetExternalBrowserDownloadsBlocked(_settings.BlockBrowserDownloads);
                _processSupervisor.SetLockdownActive(true);
                _processSupervisor.SetDriveBlockActive(_settings.BlockDriveAccess);
                DriveSecurityHelper.SetDriveAccessBlocked(_settings.BlockDriveAccess, out _);
            }
            else
            {
                // Dev / Non-Lockdown Mode for safe testing
                WindowStyle = WindowStyle.SingleBorderWindow;
                WindowState = WindowState.Normal;
                ResizeMode = ResizeMode.CanResize;
                Topmost = false;
                ShowInTaskbar = true;
                _keyboardHook.EnableLockdown(false);
                TaskbarSecurityHelper.SetTaskbarVisible(true);
                _processSupervisor.SetLockdownActive(false);
                DriveSecurityHelper.SetExternalBrowserDownloadsBlocked(_settings.BlockBrowserDownloads);
            }

            // Apply Maintenance Mode overlay state
            if (_settings.MaintenanceModeEnabled && !_isSelfUpdating)
            {
                ShowMaintenanceOverlay(_settings.MaintenanceMessage, null);
            }
            else if (!_settings.MaintenanceModeEnabled && !_isSelfUpdating)
            {
                HideMaintenanceOverlay();
            }

            // Start/Update Central Management Sync
            _centralService?.Start(_settings);
        }

        private void ShowMaintenanceOverlay(string? customMessage, string? subStatus)
        {
            if (_screenSaverWindow != null)
            {
                try { _screenSaverWindow.Close(); } catch { }
                _screenSaverWindow = null;
            }

            _processSupervisor.CloseAllTrackedProcesses();

            if (_maintenanceWindow == null)
            {
                _maintenanceWindow = new MaintenanceWindow(_settings, customMessage, subStatus)
                {
                    Owner = IsLoaded ? this : null,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen
                };
                _maintenanceWindow.AdminAccessRequested += (s, e) => PromptForAdminAccess();
                _maintenanceWindow.Show();
            }
            else
            {
                _maintenanceWindow.UpdateContent(_settings, customMessage, subStatus);
                _maintenanceWindow.Activate();
            }

            _centralService?.UpdateKioskState("Maintenance Mode", false);
        }

        private void HideMaintenanceOverlay()
        {
            if (_maintenanceWindow != null)
            {
                try { _maintenanceWindow.AllowAndClose(); } catch { }
                _maintenanceWindow = null;
                _centralService?.UpdateKioskState(TabApps.IsChecked == true ? "Applications" : "Web Browser", _screenSaverWindow != null);
                Activate();
                Focus();
            }
        }

        private void TabBrowser_Checked(object sender, RoutedEventArgs e)
        {
            if (MainBrowserControl != null && MainAppLauncherControl != null)
            {
                MainBrowserControl.Visibility = Visibility.Visible;
                MainAppLauncherControl.Visibility = Visibility.Collapsed;
                _centralService?.UpdateKioskState("Web Browser", _screenSaverWindow != null);
            }
        }

        private void TabApps_Checked(object sender, RoutedEventArgs e)
        {
            if (MainBrowserControl != null && MainAppLauncherControl != null)
            {
                MainBrowserControl.Visibility = Visibility.Collapsed;
                MainAppLauncherControl.Visibility = Visibility.Visible;
                _centralService?.UpdateKioskState("Applications", _screenSaverWindow != null);
            }
        }

        private async void ResetGuestSession(string reason = "manual")
        {
            try
            {
                // 0. Log session end & flush queued usage logs to Portal
                if (_guestSessionStartedUtc.HasValue)
                {
                    int durationSec = Math.Max(1, (int)(DateTime.UtcNow - _guestSessionStartedUtc.Value).TotalSeconds);
                    _guestSessionStartedUtc = null;
                    string reasonLabel = reason == "idle_timeout" ? "Session ended (idle timeout)"
                                       : reason == "remote" ? "Session reset by admin"
                                       : "Session ended by guest (Clear Session)";
                    _centralService?.RecordUsageEvent("session_end", reasonLabel, string.Empty, durationSec, flushSoon: true);
                }
                else
                {
                    _ = _centralService?.FlushUsageLogsAsync();
                }

                // 1. Close any launched external processes (documents, apps, games, LibreOffice, Acrobat)
                _processSupervisor.CloseAllTrackedProcesses();
                DriveSecurityHelper.KillKioskOneDriveProcesses();

                // 1b. Wipe any files left in KioskUser's Downloads folder (never touches Admin CORP account)
                if (_settings.AutoResetDownloads)
                {
                    DriveSecurityHelper.ClearGuestDownloadsFolder();
                }

                // 2. Clear browser cache, cookies, history, local storage & navigate to Home Page
                await MainBrowserControl.ClearSessionAsync();

                // 3. Explicitly enforce browser home page navigation
                string homeUrl = string.IsNullOrWhiteSpace(_settings.HomePageUrl) || _settings.HomePageUrl == "https://www.google.com" ? "https://www.google.ca" : _settings.HomePageUrl;
                MainBrowserControl.NavigateToUrl(homeUrl);

                // 4. Reset tab view back to Web Browser home tab
                TabBrowser.IsChecked = true;
                MainBrowserControl.Visibility = Visibility.Visible;
                MainAppLauncherControl.Visibility = Visibility.Collapsed;

                // 5. If a Portal app update was waiting for this guest to finish, install it now immediately
                if (_pendingDeferredUpdate.HasValue && !_isSelfUpdating)
                {
                    var pending = _pendingDeferredUpdate.Value;
                    _pendingDeferredUpdate = null;
                    _ = ExecuteSelfUpdateAsync(pending);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error resetting guest session: {ex.Message}");
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_isSelfUpdating && _settings.LockdownModeEnabled && !DriveSecurityHelper.IsAdminUserLoggedOn())
            {
                e.Cancel = true; // Prevent closing in Kiosk mode unless initiated by Admin or self-updater
            }
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            if (_settings.LockdownModeEnabled && !DriveSecurityHelper.IsAdminUserLoggedOn())
            {
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Maximized;
                }
            }
        }

        #region Admin Authorization & Exit
        private void BtnAdminSettings_Click(object sender, RoutedEventArgs e)
        {
            PromptForAdminAccess();
        }

        private void KeyboardHook_AdminHotkeyPressed(object? sender, EventArgs e)
        {
            Dispatcher.Invoke(() => PromptForAdminAccess());
        }

        private void SecretCorner_MouseDown(object sender, MouseButtonEventArgs e)
        {
            _secretClickCount++;
            if (_secretClickCount >= 3)
            {
                _secretClickCount = 0;
                PromptForAdminAccess();
            }
        }

        private void PromptForAdminAccess()
        {
            try
            {
                _processSupervisor.PauseWatcher(true);

                var authDialog = new PasswordDialog(_settings.AdminPassword)
                {
                    Owner = this,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                if (authDialog.ShowDialog() == true && authDialog.IsAuthenticated)
                {
                    var adminWindow = new AdminWindow(_settings, _configService)
                    {
                        Owner = this,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner
                    };
                    if (adminWindow.ShowDialog() == true)
                    {
                        if (adminWindow.ShouldExitApplication)
                        {
                            // Explicit exit requested by admin
                            _keyboardHook.EnableLockdown(false);
                            _processSupervisor.CloseAllTrackedProcesses();
                            Application.Current.Shutdown();
                            return;
                        }

                        if (adminWindow.SettingsChanged)
                        {
                            // Reload and re-apply settings
                            _settings = _configService.LoadConfig();
                            ApplyConfiguration();
                        }
                    }
                }
            }
            finally
            {
                _processSupervisor.PauseWatcher(false);
            }
        }
        #endregion

        #region Central Management Event Handlers
        private void CentralService_RemoteCommandReceived(object? sender, string action)
        {
            Dispatcher.Invoke(() =>
            {
                if (action.Equals("reset_session", StringComparison.OrdinalIgnoreCase))
                {
                    ResetGuestSession("remote");
                }
                else if (action.Equals("show_screensaver", StringComparison.OrdinalIgnoreCase))
                {
                    ShowScreenSaver();
                }
                else if (action.Equals("restart_app", StringComparison.OrdinalIgnoreCase))
                {
                    TaskbarSecurityHelper.SetTaskbarVisible(true);
                    System.Diagnostics.Process.Start(Environment.ProcessPath ?? System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "KioskBiz.exe"));
                    Application.Current.Shutdown();
                }
                else if (action.Equals("restart_pc", StringComparison.OrdinalIgnoreCase))
                {
                    TaskbarSecurityHelper.SetTaskbarVisible(true);
                    System.Diagnostics.Process.Start("shutdown.exe", "/r /t 0");
                }
                else if (action.Equals("auto_detect_apps", StringComparison.OrdinalIgnoreCase))
                {
                    var detected = _configService.AutoDetectInstalledApps();
                    bool addedAny = false;
                    foreach (var app in detected)
                    {
                        if (!_settings.AllowedApps.Exists(a => a.ExecutablePath.Equals(app.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                        {
                            _settings.AllowedApps.Add(app);
                            addedAny = true;
                        }
                    }
                    if (addedAny)
                    {
                        _configService.SaveConfig(_settings);
                        ApplyConfiguration(navigateHome: false);
                    }
                }
            });
        }

        private void CentralService_RemoteNavigateRequested(object? sender, string url)
        {
            Dispatcher.Invoke(() =>
            {
                if (_screenSaverWindow != null)
                {
                    _screenSaverWindow.Close();
                    _screenSaverWindow = null;
                }
                TabBrowser.IsChecked = true;
                MainBrowserControl.Visibility = Visibility.Visible;
                MainAppLauncherControl.Visibility = Visibility.Collapsed;
                MainBrowserControl.NavigateToUrl(url);
                _centralService?.UpdateKioskState("Web Browser", false);
            });
        }

        private void CentralService_RemoteConfigReceived(object? sender, AppSettings newSettings)
        {
            Dispatcher.Invoke(() =>
            {
                _settings = newSettings;
                _configService.SaveConfig(_settings);
                ApplyConfiguration(navigateHome: false);
            });
        }

        private bool IsGuestActivelyUsingKiosk()
        {
            // Never defer if screensaver or maintenance overlay is showing, or if Admin is logged on
            if (_screenSaverWindow != null || _maintenanceWindow != null) return false;
            if (DriveSecurityHelper.IsAdminUserLoggedOn()) return false;

            // Active guest = guest started a session and interacted within the last 60 seconds
            return _guestSessionStartedUtc.HasValue && GetSystemIdleTime().TotalSeconds < 60;
        }

        private void CentralService_RemoteSelfUpdateRequested(object? sender, (string Version, string Sha256) info)
        {
            Dispatcher.Invoke(async () =>
            {
                if (_isSelfUpdating) return;

                if (IsGuestActivelyUsingKiosk())
                {
                    _pendingDeferredUpdate = info;
                    string verLabel = string.IsNullOrWhiteSpace(info.Version) ? "latest" : $"v{info.Version}";
                    if (_centralService != null)
                    {
                        await _centralService.ReportUpdateStatusAsync(
                            "waiting_guest",
                            $"Guest is currently using kiosk — update ({verLabel}) will install automatically as soon as guest finishes.");
                    }
                    return;
                }

                await ExecuteSelfUpdateAsync(info);
            });
        }

        private async System.Threading.Tasks.Task ExecuteSelfUpdateAsync((string Version, string Sha256) info)
        {
            if (_isSelfUpdating) return;
            _isSelfUpdating = true;

            try
            {
                string versionLabel = string.IsNullOrWhiteSpace(info.Version) ? "latest" : $"v{info.Version}";
                ShowMaintenanceOverlay(
                    _settings.MaintenanceMessage,
                    $"Installing KioskBiz update ({versionLabel})... Please wait a moment.");

                if (_centralService != null)
                {
                    await _centralService.ReportUpdateStatusAsync("downloading", $"Downloading update ({versionLabel})...");
                }

                var result = await SelfUpdateService.DownloadAndStageUpdateAsync(
                    _settings,
                    info.Sha256,
                    progress => Dispatcher.Invoke(() =>
                    {
                        ShowMaintenanceOverlay(_settings.MaintenanceMessage, progress);
                    }));

                if (!result.Success || string.IsNullOrWhiteSpace(result.UpdaterScriptPath))
                {
                    if (_centralService != null)
                    {
                        await _centralService.ReportUpdateStatusAsync("failed", result.Message);
                    }
                    _isSelfUpdating = false;
                    if (!_settings.MaintenanceModeEnabled)
                    {
                        HideMaintenanceOverlay();
                    }
                    else
                    {
                        ShowMaintenanceOverlay(_settings.MaintenanceMessage, null);
                    }
                    return;
                }

                if (_centralService != null)
                {
                    await _centralService.ReportUpdateStatusAsync("installing", $"Update ({versionLabel}) verified. Restarting KioskBiz to apply...");
                    await _centralService.FlushUsageLogsAsync();
                }

                // Close guest apps & hand off to hidden updater script, then exit cleanly
                _processSupervisor.CloseAllTrackedProcesses();
                _keyboardHook.EnableLockdown(false);

                if (SelfUpdateService.LaunchUpdaterScript(result.UpdaterScriptPath))
                {
                    _maintenanceWindow?.AllowAndClose();
                    _maintenanceWindow = null;
                    Application.Current.Shutdown();
                    return;
                }
                else
                {
                    if (_centralService != null)
                    {
                        await _centralService.ReportUpdateStatusAsync("failed", "Failed to start updater PowerShell script.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_centralService != null)
                {
                    await _centralService.ReportUpdateStatusAsync("failed", ex.Message);
                }
            }

            _isSelfUpdating = false;
            if (!_settings.MaintenanceModeEnabled)
            {
                HideMaintenanceOverlay();
            }
        }
        #endregion

        protected override void OnClosed(EventArgs e)
        {
            _idleTimer?.Stop();
            try { _maintenanceWindow?.AllowAndClose(); } catch { }
            _centralService?.Dispose();
            _keyboardHook.Dispose();
            _processSupervisor.SetDriveBlockActive(false);
            if (!_isSelfUpdating)
            {
                DriveSecurityHelper.SetDriveAccessBlocked(false, out _);
                TaskbarSecurityHelper.SetTaskbarVisible(true);
            }
            base.OnClosed(e);
        }
    }
}