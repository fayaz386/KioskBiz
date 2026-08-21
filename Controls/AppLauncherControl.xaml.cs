using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using KioskBiz.Models;
using KioskBiz.Services;

namespace KioskBiz.Controls
{
    public partial class AppLauncherControl : UserControl
    {
        private List<AllowedApp> _apps = new List<AllowedApp>();
        private ProcessSupervisor? _processSupervisor;

        public event EventHandler<AllowedApp>? AppLaunched;

        public AppLauncherControl()
        {
            InitializeComponent();
        }

        public void LoadApps(List<AllowedApp> apps, ProcessSupervisor supervisor)
        {
            _processSupervisor = supervisor;
            _apps = apps?.Where(a => a.IsEnabled).ToList() ?? new List<AllowedApp>();

            // Force WPF ItemsControl to refresh cards immediately
            AppsItemsControl.ItemsSource = null;
            
            if (_apps.Count > 0)
            {
                AppsItemsControl.ItemsSource = _apps;
                AppsItemsControl.Visibility = Visibility.Visible;
                TxtNoApps.Visibility = Visibility.Collapsed;
            }
            else
            {
                AppsItemsControl.Visibility = Visibility.Collapsed;
                TxtNoApps.Visibility = Visibility.Visible;
            }
        }

        private void BtnLaunchApp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is AllowedApp app)
            {
                // If application is a web URL, delegate directly to MainWindow to open inside Kiosk Web Browser
                if (app.ExecutablePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    app.ExecutablePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    AppLaunched?.Invoke(this, app);
                    return;
                }

                var supervisor = _processSupervisor ?? new ProcessSupervisor();
                bool launched = supervisor.LaunchApplication(app.ExecutablePath, app.Arguments);
                if (!launched)
                {
                    MessageBox.Show($"Unable to launch application '{app.Name}'.\nPlease verify the application path: {app.ExecutablePath}",
                                    "Launch Failure", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    AppLaunched?.Invoke(this, app);
                }
            }
        }
    }
}
