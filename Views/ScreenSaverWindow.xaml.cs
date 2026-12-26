using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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
        private readonly DispatcherTimer _motionTimer = new DispatcherTimer();
        private Point _initialMousePos;
        private bool _hasCapturedInitialMouse = false;
        private DateTime _openedTime;
        private DateTime _lastMotionTickUtc;

        // Smooth burn-in protection drift state (pixels per second)
        private double _cardX = 0;
        private double _cardY = 0;
        private double _velX = 30.0;
        private double _velY = 21.0;
        private bool _positionInitialized = false;
        private const double EdgeMargin = 36.0;
        private const double ExtendedIdleDimMinutes = 20.0;
        private const double DimmedOpacity = 0.35;

        public event EventHandler? DismissRequested;

        public ScreenSaverWindow(AppSettings settings)
        {
            InitializeComponent();
            _settings = settings ?? new AppSettings();
            _openedTime = DateTime.Now;
            _lastMotionTickUtc = DateTime.UtcNow;

            ApplyBranding();

            _clockTimer.Interval = TimeSpan.FromSeconds(1);
            _clockTimer.Tick += (s, e) => UpdateClock();
            _clockTimer.Start();
            UpdateClock();

            _motionTimer.Interval = TimeSpan.FromMilliseconds(33); // ~30 FPS calm drift
            _motionTimer.Tick += MotionTimer_Tick;

            Loaded += (s, e) =>
            {
                Activate();
                Focus();
                InitializeCardPosition();
                _lastMotionTickUtc = DateTime.UtcNow;
                _motionTimer.Start();
            };

            SizeChanged += (s, e) =>
            {
                if (!_positionInitialized)
                {
                    InitializeCardPosition();
                }
            };
        }

        private void InitializeCardPosition()
        {
            double canvasW = ScreensaverCanvas.ActualWidth > 0 ? ScreensaverCanvas.ActualWidth : ActualWidth;
            double canvasH = ScreensaverCanvas.ActualHeight > 0 ? ScreensaverCanvas.ActualHeight : ActualHeight;
            BrdbCard.UpdateLayout();
            double cardW = BrdbCard.ActualWidth > 0 ? BrdbCard.ActualWidth : 540;
            double cardH = BrdbCard.ActualHeight > 0 ? BrdbCard.ActualHeight : 340;

            if (canvasW <= 0 || canvasH <= 0) return;

            _cardX = Math.Max(EdgeMargin, (canvasW - cardW) / 2.0);
            _cardY = Math.Max(EdgeMargin, (canvasH - cardH) / 2.0);
            Canvas.SetLeft(BrdbCard, _cardX);
            Canvas.SetTop(BrdbCard, _cardY);
            _positionInitialized = true;
        }

        private void MotionTimer_Tick(object? sender, EventArgs e)
        {
            DateTime nowUtc = DateTime.UtcNow;
            double dt = Math.Clamp((nowUtc - _lastMotionTickUtc).TotalSeconds, 0.005, 0.2);
            _lastMotionTickUtc = nowUtc;

            double canvasW = ScreensaverCanvas.ActualWidth;
            double canvasH = ScreensaverCanvas.ActualHeight;
            double cardW = BrdbCard.ActualWidth;
            double cardH = BrdbCard.ActualHeight;

            if (canvasW <= 0 || canvasH <= 0 || cardW <= 0 || cardH <= 0) return;

            if (!_positionInitialized)
            {
                InitializeCardPosition();
            }

            double minX = EdgeMargin;
            double minY = EdgeMargin;
            double maxX = Math.Max(minX, canvasW - cardW - EdgeMargin);
            double maxY = Math.Max(minY, canvasH - cardH - EdgeMargin);

            _cardX += _velX * dt;
            _cardY += _velY * dt;

            if (_cardX <= minX)
            {
                _cardX = minX;
                _velX = Math.Abs(_velX);
            }
            else if (_cardX >= maxX)
            {
                _cardX = maxX;
                _velX = -Math.Abs(_velX);
            }

            if (_cardY <= minY)
            {
                _cardY = minY;
                _velY = Math.Abs(_velY);
            }
            else if (_cardY >= maxY)
            {
                _cardY = maxY;
                _velY = -Math.Abs(_velY);
            }

            Canvas.SetLeft(BrdbCard, _cardX);
            Canvas.SetTop(BrdbCard, _cardY);

            // Gently dim the floating card after extended idle (20+ mins) to save monitor backlight life overnight
            double idleMinutes = (DateTime.Now - _openedTime).TotalMinutes;
            if (idleMinutes >= ExtendedIdleDimMinutes && BrdbCard.Opacity > DimmedOpacity)
            {
                BrdbCard.Opacity = Math.Max(DimmedOpacity, BrdbCard.Opacity - 0.005);
            }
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
            _motionTimer.Stop();
            DismissRequested?.Invoke(this, EventArgs.Empty);
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            _clockTimer.Stop();
            _motionTimer.Stop();
            base.OnClosed(e);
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
