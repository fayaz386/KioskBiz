using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using KioskBiz.Models;
using KioskBiz.Services;

namespace KioskBiz.Admin
{
    public partial class AdminWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly ConfigService _configService;

        public bool ShouldExitApplication { get; private set; } = false;
        public bool SettingsChanged { get; private set; } = false;

        private ObservableCollection<AllowedApp> _allowedAppsList = new ObservableCollection<AllowedApp>();
        private ObservableCollection<string> _blockedDomainsList = new ObservableCollection<string>();
        private ObservableCollection<string> _blockedKeywordsList = new ObservableCollection<string>();

        public AdminWindow(AppSettings settings, ConfigService configService)
        {
            InitializeComponent();
            _settings = settings ?? new AppSettings();
            _configService = configService ?? new ConfigService();

            LoadSettingsIntoUI();
        }

        private void LoadSettingsIntoUI()
        {
            // General & Security & Branding & Central Management
            TxtHotelName.Text = _settings.HotelName;
            TxtLogoPath.Text = _settings.LogoImagePath;
            ChkLockdownMode.IsChecked = _settings.LockdownModeEnabled;
            TxtHomePageUrl.Text = _settings.HomePageUrl;
            TxtIdleTimeout.Text = _settings.IdleTimeoutMinutes.ToString();
            ChkEnableScreensaver.IsChecked = _settings.EnableScreenSaver;
            TxtIdleTimeoutSeconds.Text = (_settings.IdleTimeoutSeconds > 0 ? _settings.IdleTimeoutSeconds : 240).ToString();
            ChkCentralSync.IsChecked = _settings.CentralSyncEnabled;
            TxtKioskDisplayName.Text = string.IsNullOrWhiteSpace(_settings.KioskDisplayName) ? Environment.MachineName : _settings.KioskDisplayName;
            TxtCentralServerUrl.Text = _settings.CentralServerUrl;
            TxtCentralApiKey.Text = _settings.CentralApiKey;
            TxtSyncIntervalMinutes.Text = (_settings.SyncIntervalMinutes > 0 ? _settings.SyncIntervalMinutes : 30).ToString();
            ChkAllowLiveView.IsChecked = _settings.AllowRemoteLiveView;
            TxtKioskId.Text = _settings.KioskId;

            // USB & Drive Security & Downloads
            ChkBlockUsbStorage.IsChecked = UsbSecurityHelper.IsUsbStorageBlocked();
            ChkBlockDownloads.IsChecked = _settings.BlockBrowserDownloads;
            ChkBlockDriveAccess.IsChecked = _settings.BlockDriveAccess;

            // Printer Configuration
            LoadPrintersUI();
            ChkShowPrintDialog.IsChecked = _settings.ShowPrintDialog;

            // Allowed Apps
            _allowedAppsList = new ObservableCollection<AllowedApp>(_settings.AllowedApps ?? new List<AllowedApp>());
            LstAllowedApps.ItemsSource = _allowedAppsList;

            // Web Filtering
            ChkFilterEnabled.IsChecked = _settings.FilterEnabled;
            ChkBlockAdult.IsChecked = _settings.BlockAdultContent;

            _blockedDomainsList = new ObservableCollection<string>(_settings.BlockedDomains ?? new List<string>());
            LstBlockedDomains.ItemsSource = _blockedDomainsList;

            _blockedKeywordsList = new ObservableCollection<string>(_settings.BlockedKeywords ?? new List<string>());
            LstBlockedKeywords.ItemsSource = _blockedKeywordsList;

            // Auto Login
            TxtAutoLoginUser.Text = string.IsNullOrWhiteSpace(_settings.AutoLoginUsername) ? "KioskUser" : _settings.AutoLoginUsername;
        }

        private void LoadPrintersUI()
        {
            var printerService = new PrinterService();
            var printers = printerService.GetInstalledPrinters();
            
            CmbPrinters.Items.Clear();
            CmbPrinters.Items.Add("(Use Windows System Default Printer)");

            string selected = "(Use Windows System Default Printer)";
            foreach (var p in printers)
            {
                string displayName = p.IsDefault ? $"{p.Name} (Default)" : p.Name;
                CmbPrinters.Items.Add(p.Name);

                if (!string.IsNullOrWhiteSpace(_settings.DesignatedPrinterName) && 
                    p.Name.Equals(_settings.DesignatedPrinterName, StringComparison.OrdinalIgnoreCase))
                {
                    selected = p.Name;
                }
            }

            CmbPrinters.SelectedItem = selected;
        }

        private void BtnRefreshPrinters_Click(object sender, RoutedEventArgs e)
        {
            LoadPrintersUI();
            MessageBox.Show("Installed printer list refreshed.", "Printers Refreshed", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private async void BtnTestCentralConnection_Click(object sender, RoutedEventArgs e)
        {
            BtnTestCentralConnection.IsEnabled = false;
            BtnTestCentralConnection.Content = "Testing...";
            try
            {
                var (success, message) = await CentralManagementService.TestConnectionAsync(
                    TxtCentralServerUrl.Text,
                    TxtCentralApiKey.Text);

                MessageBox.Show(message,
                    success ? "Portal Connected" : "Connection Failed",
                    MessageBoxButton.OK,
                    success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            finally
            {
                BtnTestCentralConnection.Content = "🔌 Test Connection";
                BtnTestCentralConnection.IsEnabled = true;
            }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            // Update Password if filled
            if (!string.IsNullOrWhiteSpace(TxtNewPassword.Password))
            {
                if (TxtNewPassword.Password != TxtConfirmPassword.Password)
                {
                    MessageBox.Show("New Admin Password and Confirm Password do not match.", "Password Mismatch", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                _settings.AdminPassword = TxtNewPassword.Password;
            }

            // General & Branding & Central Management
            _settings.HotelName = TxtHotelName.Text.Trim();
            _settings.LogoImagePath = TxtLogoPath.Text.Trim();
            _settings.LockdownModeEnabled = ChkLockdownMode.IsChecked == true;
            _settings.HomePageUrl = TxtHomePageUrl.Text.Trim();
            _settings.CentralSyncEnabled = ChkCentralSync.IsChecked == true;
            _settings.KioskDisplayName = string.IsNullOrWhiteSpace(TxtKioskDisplayName.Text) ? Environment.MachineName : TxtKioskDisplayName.Text.Trim();
            _settings.CentralServerUrl = TxtCentralServerUrl.Text.Trim();
            _settings.CentralApiKey = TxtCentralApiKey.Text.Trim();
            if (int.TryParse(TxtSyncIntervalMinutes.Text, out int syncMins) && syncMins >= 1 && syncMins <= 1440)
            {
                _settings.SyncIntervalMinutes = syncMins;
            }
            else
            {
                _settings.SyncIntervalMinutes = 30;
            }
            _settings.AllowRemoteLiveView = ChkAllowLiveView.IsChecked == true;

            // USB Storage & Drive & Download Security
            bool shouldBlockUsb = ChkBlockUsbStorage.IsChecked == true;
            _settings.BlockUsbStorage = shouldBlockUsb;
            UsbSecurityHelper.SetUsbStorageBlocked(shouldBlockUsb, out _);

            _settings.BlockBrowserDownloads = ChkBlockDownloads.IsChecked == true;
            _settings.BlockDriveAccess = ChkBlockDriveAccess.IsChecked == true;
            DriveSecurityHelper.SetDriveAccessBlocked(_settings.BlockDriveAccess, out _);

            // Printer Configuration
            string selectedPrinter = CmbPrinters.SelectedItem as string ?? string.Empty;
            if (selectedPrinter.StartsWith("(")) selectedPrinter = string.Empty;
            _settings.DesignatedPrinterName = selectedPrinter;
            _settings.ShowPrintDialog = ChkShowPrintDialog.IsChecked == true;

            if (int.TryParse(TxtIdleTimeout.Text, out int timeout) && timeout > 0)
            {
                _settings.IdleTimeoutMinutes = timeout;
            }

            _settings.EnableScreenSaver = ChkEnableScreensaver.IsChecked == true;
            if (int.TryParse(TxtIdleTimeoutSeconds.Text, out int seconds) && seconds > 0)
            {
                _settings.IdleTimeoutSeconds = seconds;
                _settings.IdleTimeoutMinutes = (int)Math.Ceiling(seconds / 60.0);
            }

            // Allowed Apps
            _settings.AllowedApps = _allowedAppsList.ToList();

            // Web Filtering
            _settings.FilterEnabled = ChkFilterEnabled.IsChecked == true;
            _settings.BlockAdultContent = ChkBlockAdult.IsChecked == true;
            _settings.BlockedDomains = _blockedDomainsList.ToList();
            _settings.BlockedKeywords = _blockedKeywordsList.ToList();

            // Auto Login
            _settings.AutoLoginUsername = TxtAutoLoginUser.Text.Trim();

            // Save via ConfigService
            if (!_configService.SaveConfig(_settings, out string saveError))
            {
                MessageBox.Show($"Unable to save settings to disk:\n{saveError}", "Save Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            SettingsChanged = true;

            MessageBox.Show("Settings saved successfully!", "Configuration Saved", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnExitApp_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Are you sure you want to completely exit the Kiosk application?", 
                                "Exit Kiosk", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                TaskbarSecurityHelper.SetTaskbarVisible(true);
                ShouldExitApplication = true;
                DialogResult = true;
                Close();
            }
        }

        private void BtnRestartApp_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Are you sure you want to RESTART KioskBiz software now?", 
                                "Restart Application", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                TaskbarSecurityHelper.SetTaskbarVisible(true);
                Process.Start(Environment.ProcessPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "KioskBiz.exe"));
                Application.Current.Shutdown();
            }
        }

        private void BtnRestartPC_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Are you sure you want to RESTART the computer now?", 
                                "Restart Computer", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                TaskbarSecurityHelper.SetTaskbarVisible(true);
                Process.Start("shutdown.exe", "/r /t 0");
            }
        }

        #region App Management Handlers
        private void BtnAutoDetectApps_Click(object sender, RoutedEventArgs e)
        {
            var detected = _configService.AutoDetectInstalledApps();
            int addedCount = 0;
            foreach (var app in detected)
            {
                if (!_allowedAppsList.Any(a => a.ExecutablePath.Equals(app.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                {
                    _allowedAppsList.Add(app);
                    addedCount++;
                }
            }

            MessageBox.Show($"Auto-detected and added {addedCount} application(s).", "Auto-Detect Results", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnRemoveApp_Click(object sender, RoutedEventArgs e)
        {
            if (LstAllowedApps.SelectedItem is AllowedApp app)
            {
                _allowedAppsList.Remove(app);
            }
        }

        private void BtnBrowseLogo_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp;*.svg)|*.png;*.jpg;*.jpeg;*.bmp;*.svg|All Files (*.*)|*.*",
                Title = "Select Hotel Logo Image"
            };

            if (dialog.ShowDialog() == true)
            {
                TxtLogoPath.Text = dialog.FileName;
            }
        }

        private void BtnBrowseApp_Click(object sender, RoutedEventArgs e)
        {
            bool wasBlocked = DriveSecurityHelper.IsDriveAccessBlocked();
            if (wasBlocked)
            {
                DriveSecurityHelper.SetDriveAccessBlocked(false, out _);
            }

            try
            {
                var dialog = new OpenFileDialog
                {
                    Filter = "Executable Files (*.exe)|*.exe|All Files (*.*)|*.*",
                    Title = "Select Application Executable"
                };

                if (dialog.ShowDialog() == true)
                {
                    TxtAppPath.Text = dialog.FileName;
                    if (string.IsNullOrWhiteSpace(TxtAppName.Text))
                    {
                        TxtAppName.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
                    }
                }
            }
            finally
            {
                if (wasBlocked && ChkBlockDriveAccess.IsChecked == true)
                {
                    DriveSecurityHelper.SetDriveAccessBlocked(true, out _);
                }
            }
        }

        private void BtnAddApp_Click(object sender, RoutedEventArgs e)
        {
            string name = TxtAppName.Text.Trim();
            string path = TxtAppPath.Text.Trim();
            string category = string.IsNullOrWhiteSpace(TxtAppCategory.Text) ? "General" : TxtAppCategory.Text.Trim();

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path))
            {
                MessageBox.Show("Please enter both an Application Name and Executable Path.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool isUri = path.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (!isUri && !File.Exists(path))
            {
                MessageBox.Show("The specified executable path does not exist on this machine.", "File Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _allowedAppsList.Add(new AllowedApp
            {
                Name = name,
                ExecutablePath = path,
                Category = category,
                IsEnabled = true
            });

            TxtAppName.Clear();
            TxtAppPath.Clear();
        }
        #endregion

        #region Web Filtering Handlers
        private void BtnAddDomain_Click(object sender, RoutedEventArgs e)
        {
            string domain = TxtNewDomain.Text.Trim().ToLower();
            if (!string.IsNullOrWhiteSpace(domain) && !_blockedDomainsList.Contains(domain))
            {
                _blockedDomainsList.Add(domain);
                TxtNewDomain.Clear();
            }
        }

        private void BtnRemoveDomain_Click(object sender, RoutedEventArgs e)
        {
            if (LstBlockedDomains.SelectedItem is string domain)
            {
                _blockedDomainsList.Remove(domain);
            }
        }

        private void BtnAddKeyword_Click(object sender, RoutedEventArgs e)
        {
            string keyword = TxtNewKeyword.Text.Trim().ToLower();
            if (!string.IsNullOrWhiteSpace(keyword) && !_blockedKeywordsList.Contains(keyword))
            {
                _blockedKeywordsList.Add(keyword);
                TxtNewKeyword.Clear();
            }
        }

        private void BtnRemoveKeyword_Click(object sender, RoutedEventArgs e)
        {
            if (LstBlockedKeywords.SelectedItem is string keyword)
            {
                _blockedKeywordsList.Remove(keyword);
            }
        }
        #endregion

        #region Auto Login Registry Generation
        private bool ValidateKioskUserCredentials(out string user, out string pass)
        {
            user = TxtAutoLoginUser.Text.Trim();
            pass = TxtAutoLoginPass.Password;
            string confirm = TxtAutoLoginPassConfirm.Password;

            if (string.IsNullOrWhiteSpace(user))
            {
                MessageBox.Show("Please enter a Windows Kiosk username.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            if (string.IsNullOrWhiteSpace(pass))
            {
                MessageBox.Show("Blank passwords are NOT allowed for the Kiosk account.\n\nPlease enter a password in 'KioskUser Password (Required)' and confirm it.", 
                                "Password Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                TxtAutoLoginPass.Focus();
                return false;
            }

            if (pass != confirm)
            {
                MessageBox.Show("KioskUser Password and Confirm KioskUser Password do not match.", 
                                "Password Mismatch", MessageBoxButton.OK, MessageBoxImage.Warning);
                TxtAutoLoginPassConfirm.Focus();
                return false;
            }

            return true;
        }

        private void BtnUpdateKioskUserPassword_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateKioskUserCredentials(out string user, out string pass)) return;

            bool updated = AutoLoginHelper.UpdateWindowsUserPassword(user, pass, out string message);
            if (updated)
            {
                MessageBox.Show(message, "Password Updated", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show($"Unable to update password for '{user}':\n{message}\n\nNote: Updating a Windows user password requires Administrator rights.", 
                                "Password Update Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnApplyAutoLoginDirect_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateKioskUserCredentials(out string user, out string pass)) return;

            bool success = AutoLoginHelper.ApplyAutoLoginDirect(user, pass, out string error);
            if (success)
            {
                MessageBox.Show($"Windows Auto-Login AND Startup Shortcut created successfully for user '{user}'!\n\nThe account password was synced and set to NEVER expire.\nNext time Windows restarts, it will automatically log into '{user}' and launch KioskBiz.", 
                                "Auto-Login & Auto-Start Configured", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show($"Unable to update Windows Registry directly:\n{error}\n\nFallback: Click 'Export .reg File', right-click the file, and select 'Merge'.", 
                                "Registry Access Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnCreateStartupShortcut_Click(object sender, RoutedEventArgs e)
        {
            string user = TxtAutoLoginUser.Text.Trim();
            if (string.IsNullOrWhiteSpace(user))
            {
                MessageBox.Show("Please enter a Windows Kiosk username.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string currentExe = Environment.ProcessPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "KioskBiz.exe");
            bool created = AutoLoginHelper.CreateStartupShortcutForUser(user, currentExe, out string err);

            if (created)
            {
                MessageBox.Show($"Startup shortcut created successfully for Windows user '{user}'!\n\nShortcut location:\nC:\\Users\\{user}\\AppData\\Roaming\\Microsoft\\Windows\\Start Menu\\Programs\\Startup\\KioskBiz.lnk", 
                                "Shortcut Created", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show($"Unable to create shortcut for '{user}':\n{err}", "Shortcut Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnCreateKioskUserAccount_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateKioskUserCredentials(out string user, out string pass)) return;

            bool created = AutoLoginHelper.CreateWindowsUserAccount(user, pass, out string message);
            if (created)
            {
                MessageBox.Show($"Windows User Account '{user}' created/configured successfully with a non-expiring password!\n\nNow click 'Enable Auto-Login & Auto-Start (1-Click)' to complete setup.", 
                                "Account Created", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show($"Account Creation Result:\n{message}\n\nNote: Creating a Windows user requires Administrator rights and must meet Windows password rules.", 
                                "Account Creation Notice", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnGenAutoLoginReg_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateKioskUserCredentials(out string user, out string pass)) return;

            string script = AutoLoginHelper.GenerateAutoLoginRegScript(user, pass);
            string tempFile = AutoLoginHelper.ExportScriptToTempFile(script);

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{tempFile}\"",
                UseShellExecute = true
            });

            MessageBox.Show($"Auto-login registry script generated successfully!\nFile location:\n{tempFile}\n\nRight-click this .reg file and select 'Merge' on the target kiosk PC to apply.", 
                            "Registry Script Created", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnDisableAutoLoginReg_Click(object sender, RoutedEventArgs e)
        {
            bool disabled = AutoLoginHelper.ForceBreakAutoLoginNow(out string err);
            if (disabled)
            {
                MessageBox.Show("Windows Auto-Login has been FORCE DISABLED in Windows Registry.\n\nNext time you restart the computer, Windows will stop looping and display the login screen so you can select 'CORP' (Administrator).", 
                                "Auto-Login Disabled", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show($"Unable to disable Windows Auto-Login:\n{err}", "Disable Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        #endregion
    }
}
