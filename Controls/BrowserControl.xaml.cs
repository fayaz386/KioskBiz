using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using KioskBiz.Models;
using KioskBiz.Services;

namespace KioskBiz.Controls
{
    public partial class BrowserControl : UserControl
    {
        private AppSettings _settings = new AppSettings();
        private readonly WebFilterEngine _filterEngine = new WebFilterEngine();
        private bool _isInitialized = false;

        public event EventHandler? ResetSessionRequested;

        public BrowserControl()
        {
            InitializeComponent();
            InitializeWebViewAsync();
        }

        public void ApplySettings(AppSettings settings)
        {
            _settings = settings ?? new AppSettings();
            if (_isInitialized && WebViewHost.CoreWebView2 != null)
            {
                NavigateToUrl(_settings.HomePageUrl);
            }
        }

        private async void InitializeWebViewAsync()
        {
            try
            {
                string userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "KioskBiz", "WebView2Data");

                var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await WebViewHost.EnsureCoreWebView2Async(environment);

                _isInitialized = true;
                WebViewHost.CoreWebView2.Settings.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";
                WebViewHost.CoreWebView2.SourceChanged += CoreWebView2_SourceChanged;
                WebViewHost.CoreWebView2.ContentLoading += (s, e) => LoadingBar.Visibility = Visibility.Visible;
                WebViewHost.CoreWebView2.DOMContentLoaded += (s, e) => LoadingBar.Visibility = Visibility.Collapsed;
                WebViewHost.CoreWebView2.DownloadStarting += CoreWebView2_DownloadStarting;

                if (!string.IsNullOrWhiteSpace(_settings.HomePageUrl))
                {
                    NavigateToUrl(_settings.HomePageUrl);
                }
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"WebView2 Initialization Error: {ex.Message}";
            }
        }

        private void WebViewHost_NavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (e.Uri == null) return;

            // Check URL with WebFilterEngine
            var filterResult = _filterEngine.EvaluateUrl(e.Uri, _settings);
            if (filterResult.IsBlocked)
            {
                e.Cancel = true;
                string blockedHtml = _filterEngine.GetBlockedPageHtml(e.Uri, filterResult.Reason, filterResult.BlockedRule);
                WebViewHost.CoreWebView2.NavigateToString(blockedHtml);
                TxtStatus.Text = $"Blocked: {filterResult.Reason}";
                return;
            }

            TxtStatus.Text = $"Navigating to {e.Uri}...";
        }

        private void CoreWebView2_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
        {
            if (WebViewHost.CoreWebView2 != null)
            {
                TxtUrl.Text = WebViewHost.CoreWebView2.Source;
                TxtStatus.Text = "Ready";
            }
        }

        public void NavigateToUrl(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return;

            input = input.Trim();
            string targetUrl;
            string cleanInput = input.ToLowerInvariant();

            // Direct match for typing "google", "google.com", or "www.google.com"
            if (cleanInput == "google" || cleanInput == "google.com" || cleanInput == "www.google.com")
            {
                targetUrl = "https://www.google.com";
            }
            // Check if input is already a complete URL scheme
            else if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                     input.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                     input.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                targetUrl = input;
            }
            // Check if input is a valid domain or IP (contains '.' without spaces)
            else if (input.Contains(".") && !input.Contains(" ") && !input.EndsWith("."))
            {
                targetUrl = "https://" + input;
            }
            else if (input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                     input.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase))
            {
                targetUrl = "http://" + input;
            }
            else
            {
                // Treat as Google Search query (e.g. typing "news", "weather", "hotel near me")
                targetUrl = "https://www.google.com/search?q=" + Uri.EscapeDataString(input);
            }

            if (_isInitialized && WebViewHost.CoreWebView2 != null)
            {
                try
                {
                    WebViewHost.CoreWebView2.Navigate(targetUrl);
                }
                catch (Exception ex)
                {
                    TxtStatus.Text = $"Navigation Error: {ex.Message}";
                }
            }
        }

        private void TxtUrl_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                NavigateToUrl(TxtUrl.Text);
            }
        }

        private void BtnGo_Click(object sender, RoutedEventArgs e)
        {
            NavigateToUrl(TxtUrl.Text);
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            if (WebViewHost.CanGoBack) WebViewHost.GoBack();
        }

        private void BtnForward_Click(object sender, RoutedEventArgs e)
        {
            if (WebViewHost.CanGoForward) WebViewHost.GoForward();
        }

        private void BtnReload_Click(object sender, RoutedEventArgs e)
        {
            WebViewHost.Reload();
        }

        private void CoreWebView2_DownloadStarting(object sender, Microsoft.Web.WebView2.Core.CoreWebView2DownloadStartingEventArgs e)
        {
            if (_settings.BlockBrowserDownloads)
            {
                e.Cancel = true;
                Dispatcher.Invoke(() =>
                {
                    MessageBox.Show("File downloads are disabled on this business center kiosk for security.", 
                                    "Downloads Blocked", MessageBoxButton.OK, MessageBoxImage.Warning);
                });
            }
        }

        private void BtnHome_Click(object sender, RoutedEventArgs e)
        {
            NavigateToUrl(_settings.HomePageUrl);
        }

        private async void BtnPrint_Click(object sender, RoutedEventArgs e)
        {
            if (_isInitialized && WebViewHost.CoreWebView2 != null)
            {
                try
                {
                    await WebViewHost.CoreWebView2.ExecuteScriptAsync("window.print()");
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Unable to open print dialog: {ex.Message}", "Print Error", 
                                    MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        private async void BtnResetSession_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Are you sure you want to end your session? This will clear browser history and cookies for security.", 
                                "End Kiosk Session", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                await ClearSessionAsync();
                ResetSessionRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        public async System.Threading.Tasks.Task ClearSessionAsync()
        {
            if (_isInitialized && WebViewHost.CoreWebView2 != null)
            {
                try
                {
                    // Clear browser data (cookies, cache, history)
                    await WebViewHost.CoreWebView2.Profile.ClearBrowsingDataAsync(
                        CoreWebView2BrowsingDataKinds.BrowsingHistory |
                        CoreWebView2BrowsingDataKinds.Cookies |
                        CoreWebView2BrowsingDataKinds.CacheStorage |
                        CoreWebView2BrowsingDataKinds.DiskCache |
                        CoreWebView2BrowsingDataKinds.LocalStorage);

                    NavigateToUrl(_settings.HomePageUrl);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error clearing session data: {ex.Message}");
                }
            }
        }
    }
}
