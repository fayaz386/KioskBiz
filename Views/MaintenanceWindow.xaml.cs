using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using KioskBiz.Models;

namespace KioskBiz.Views
{
    public partial class MaintenanceWindow : Window
    {
        private bool _allowClose = false;
        private int _secretClickCount = 0;

        public event EventHandler? AdminAccessRequested;

        public MaintenanceWindow(AppSettings settings, string? customMessage = null, string? subStatus = null)
        {
            InitializeComponent();
            UpdateContent(settings, customMessage, subStatus);
        }

        public void UpdateContent(AppSettings settings, string? customMessage = null, string? subStatus = null)
        {
            TxtHotelName.Text = string.IsNullOrWhiteSpace(settings?.HotelName)
                ? "Hotel Business Centre"
                : settings.HotelName;

            string msg = !string.IsNullOrWhiteSpace(customMessage)
                ? customMessage.Trim()
                : (!string.IsNullOrWhiteSpace(settings?.MaintenanceMessage)
                    ? settings.MaintenanceMessage.Trim()
                    : "Maintenance Mode. Not currently available. Sorry for Inconvenience.");

            TxtMaintenanceMessage.Text = msg;

            if (!string.IsNullOrWhiteSpace(subStatus))
            {
                TxtSubStatus.Text = subStatus;
            }
            else
            {
                TxtSubStatus.Text = "This business centre computer is temporarily offline for scheduled updates. Please check back shortly or contact the Front Desk for assistance.";
            }

            try
            {
                string logoPath = settings?.LogoImagePath ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(logoPath))
                {
                    if (!Path.IsPathRooted(logoPath))
                    {
                        logoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, logoPath);
                    }

                    if (File.Exists(logoPath))
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.UriSource = new Uri(logoPath, UriKind.Absolute);
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.EndInit();
                        ImgHotelLogo.Source = bitmap;
                        ImgHotelLogo.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        ImgHotelLogo.Visibility = Visibility.Collapsed;
                    }
                }
            }
            catch
            {
                ImgHotelLogo.Visibility = Visibility.Collapsed;
            }
        }

        public void AllowAndClose()
        {
            _allowClose = true;
            Close();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
            }
        }

        private void SecretCorner_MouseDown(object sender, MouseButtonEventArgs e)
        {
            _secretClickCount++;
            if (_secretClickCount >= 3)
            {
                _secretClickCount = 0;
                AdminAccessRequested?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
