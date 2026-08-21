using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KioskBiz.Models;

namespace KioskBiz.Views
{
    public partial class ScreenSaverWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly DispatcherTimer _clockTimer = new DispatcherTimer();
        private Point _initialMousePos;
        private bool _hasCapturedInitialMouse = false;
        private DateTime _openedTime;

        public event EventHandler? DismissRequested;

        public ScreenSaverWindow(AppSettings settings)
        {
            InitializeComponent();
            _settings = settings ?? new AppSettings();
            _openedTime = DateTime.Now;

            ApplyBranding();

            _clockTimer.Interval = TimeSpan.FromSeconds(1);
            _clockTimer.Tick += (s, e) => UpdateClock();
            _clockTimer.Start();
            UpdateClock();

            Loaded += (s, e) =>
            {
                Activate();
                Focus();
            };
        }

        private void ApplyBranding()
        {
            TxtHotelName.Text = string.IsNullOrWhiteSpace(_settings.HotelName)
                ? "Holiday Inn & Suites Business Centre"
                : _settings.HotelName;

            try
            {
                string logoPath = _settings.LogoImagePath;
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
        }

        private void UpdateClock()
        {
            TxtTimeDate.Text = DateTime.Now.ToString("h:mm:ss tt   |   dddd, MMMM d, yyyy");
        }

        private void Dismiss()
        {
            if ((DateTime.Now - _openedTime).TotalMilliseconds < 400) return; // Prevent accidental instant close on trigger

            _clockTimer.Stop();
            DismissRequested?.Invoke(this, EventArgs.Empty);
            Close();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            Dismiss();
        }

        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Dismiss();
        }

        private void Window_TouchDown(object sender, TouchEventArgs e)
        {
            Dismiss();
        }

        private void Window_MouseMove(object sender, MouseEventArgs e)
        {
            Point currentPos = e.GetPosition(this);
            if (!_hasCapturedInitialMouse)
            {
                _initialMousePos = currentPos;
                _hasCapturedInitialMouse = true;
                return;
            }

            // Dismiss if mouse moved significantly (> 20 pixels)
            if (Math.Abs(currentPos.X - _initialMousePos.X) > 20 ||
                Math.Abs(currentPos.Y - _initialMousePos.Y) > 20)
            {
                Dismiss();
            }
        }
    }
}
