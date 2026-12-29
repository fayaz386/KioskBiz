using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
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
        public event EventHandler<string>? CurrentUrlChanged;
        public event EventHandler<string>? SiteVisited;
        public event EventHandler<(string Url, string Reason)>? SiteBlocked;
        public event EventHandler<string>? DownloadBlocked;
        public event EventHandler<string>? PrintRequested;

        private string _lastLoggedUrl = string.Empty;
        private DateTime _lastLoggedUrlUtc = DateTime.MinValue;
        private bool _suppressNextHomeVisitLog = true;
        private string _lastAutoRetriedUrl = string.Empty;

        public BrowserControl()
        {
            InitializeComponent();
            InitializeWebViewAsync();
        }

        public void ApplySettings(AppSettings settings, bool navigateHome = true)
        {
            string previousHome = _settings?.HomePageUrl ?? string.Empty;
            _settings = settings ?? new AppSettings();
            if (_isInitialized && WebViewHost.CoreWebView2 != null &&
                (navigateHome || !string.Equals(previousHome, _settings.HomePageUrl, StringComparison.OrdinalIgnoreCase)))
            {
                _suppressNextHomeVisitLog = true;
                NavigateToUrl(_settings.HomePageUrl);
            }
        }

        private static void CleanupOldWebViewFolders(string baseKioskDir, string currentFolderName)
        {
            try
            {
                if (!Directory.Exists(baseKioskDir)) return;
                foreach (string dir in Directory.GetDirectories(baseKioskDir, "WebView2Data*"))
                {
                    string name = Path.GetFileName(dir);
                    if (name.Equals(currentFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
            catch { }
        }

        private async void InitializeWebViewAsync()
        {
            string baseKioskDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "KioskBiz");

            // Always start with a fresh, clean WebView2 profile folder per launch (just like a fresh Edge profile).
            // Prevents stale/corrupted cache, Akamai bot tokens, Service Workers, and 0x8007139F lock collisions.
            string sessionFolderName = $"WebView2Data_{Environment.ProcessId}";
            string sessionFolder = Path.Combine(baseKioskDir, sessionFolderName);
            System.Threading.Tasks.Task.Run(() => CleanupOldWebViewFolders(baseKioskDir, sessionFolderName));

            // Match regular Microsoft Edge's default network stack (QUIC/HTTP3, TLS, User-Agent, Client Hints)
            // so strict WAF sites like ihg.com load identically to Microsoft Edge.
            const string minimalFlags = "--disable-notifications --no-first-run --no-default-browser-check";

            var attempts = new (string Folder, string? Flags, int DelayMs)[]
            {
                (sessionFolder, minimalFlags, 0),
                (sessionFolder + "_retry", null, 1200)
            };

            Exception? lastEx = null;
            bool ready = false;

            foreach (var attempt in attempts)
            {
                try
                {
                    if (attempt.DelayMs > 0)
                    {
                        await System.Threading.Tasks.Task.Delay(attempt.DelayMs);
                    }

                    Directory.CreateDirectory(attempt.Folder);
                    var envOptions = string.IsNullOrEmpty(attempt.Flags)
                        ? null
                        : new CoreWebView2EnvironmentOptions(attempt.Flags);
                    var environment = await CoreWebView2Environment.CreateAsync(null, attempt.Folder, envOptions);
                    await WebViewHost.EnsureCoreWebView2Async(environment);
                    ready = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                }
            }

            if (!ready || WebViewHost.CoreWebView2 == null)
            {
                TxtStatus.Text = $"WebView2 Initialization Error: {lastEx?.Message ?? "Unable to initialize WebView2 runtime."}";
                return;
            }

            try
            {
                _isInitialized = true;
                var core = WebViewHost.CoreWebView2;

                // Disable browser-level popups, password prompts, autofill popups, and script dialogs
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultScriptDialogsEnabled = false;

                // Wire security & anti-popup handlers
                core.SourceChanged += CoreWebView2_SourceChanged;
                core.ContentLoading += (s, e) => LoadingBar.Visibility = Visibility.Visible;
                core.DOMContentLoaded += (s, e) => LoadingBar.Visibility = Visibility.Collapsed;
                core.NavigationCompleted += CoreWebView2_NavigationCompleted;
                core.DownloadStarting += CoreWebView2_DownloadStarting;
                core.PermissionRequested += CoreWebView2_PermissionRequested;
                core.NewWindowRequested += CoreWebView2_NewWindowRequested;
                core.ContextMenuRequested += CoreWebView2_ContextMenuRequested;

                // Intercept Google promo callout requests & Edge client-hint headers ONLY on Google domains
                core.AddWebResourceRequestedFilter("*://*.google.com/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("*://*.google.ca/*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += CoreWebView2_WebResourceRequested;

                // Inject anti-notification & Google Chrome-promo blocker on every page/frame
                await core.AddScriptToExecuteOnDocumentCreatedAsync(GetAntiPopupAndPromoScript());

                if (!string.IsNullOrWhiteSpace(_settings.HomePageUrl))
                {
                    _suppressNextHomeVisitLog = true;
                    NavigateToUrl(_settings.HomePageUrl);
                }
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"WebView2 Initialization Error: {ex.Message}";
            }
        }

        private async void CoreWebView2_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (WebViewHost.CoreWebView2 == null) return;
            try
            {
                string url = WebViewHost.CoreWebView2.Source ?? string.Empty;

                if (!e.IsSuccess)
                {
                    TxtStatus.Text = $"Page load failed ({e.WebErrorStatus}, HTTP {e.HttpStatusCode})";

                    // Auto-retry once on transient network/protocol errors (e.g., ERR_FAILED / ConnectionAborted)
                    if (!string.IsNullOrWhiteSpace(url) &&
                        (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
                        !url.Equals(_lastAutoRetriedUrl, StringComparison.OrdinalIgnoreCase) &&
                        (e.WebErrorStatus == CoreWebView2WebErrorStatus.UnexpectedError ||
                         e.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted ||
                         e.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionReset ||
                         e.WebErrorStatus == CoreWebView2WebErrorStatus.Disconnected))
                    {
                        _lastAutoRetriedUrl = url;
                        await System.Threading.Tasks.Task.Delay(1200);
                        if (WebViewHost.CoreWebView2 != null)
                        {
                            WebViewHost.CoreWebView2.Navigate(url);
                        }
                    }
                    return;
                }

                _lastAutoRetriedUrl = string.Empty;
                TxtStatus.Text = "Ready";

                if (url.Contains("google.", StringComparison.OrdinalIgnoreCase))
                {
                    await WebViewHost.CoreWebView2.ExecuteScriptAsync("if (window.__kioskHideGooglePromos) window.__kioskHideGooglePromos();");
                }
            }
            catch { }
        }

        private void CoreWebView2_ContextMenuRequested(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
        {
            if (!_settings.BlockBrowserDownloads) return;

            try
            {
                // Remove all save/download/inspect items from right-click menu while preserving Copy, Paste, Print, Back, Forward
                for (int i = e.MenuItems.Count - 1; i >= 0; i--)
                {
                    string name = (e.MenuItems[i].Name ?? string.Empty).ToLowerInvariant();
                    if (name.Contains("save") ||
                        name.Contains("download") ||
                        name.Contains("inspect") ||
                        name.Contains("viewsource") ||
                        name.Contains("devtools") ||
                        name.Contains("openlinkinnewwindow") ||
                        name.Contains("createqrcode") ||
                        name.Contains("share") ||
                        name.Contains("webcapture"))
                    {
                        e.MenuItems.RemoveAt(i);
                    }
                }
            }
            catch { }
        }

        private void CoreWebView2_PermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            // Silently deny notifications, geolocation, camera, mic, etc. so no browser permission popups appear
            e.State = CoreWebView2PermissionState.Deny;
            e.Handled = true;
        }

        private void CoreWebView2_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            // Block all separate popup windows; open user-clicked links inside the current kiosk tab
            e.Handled = true;

            if (e.IsUserInitiated && !string.IsNullOrWhiteSpace(e.Uri) &&
                (e.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 e.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                var filterResult = _filterEngine.EvaluateUrl(e.Uri, _settings);
                if (!filterResult.IsBlocked && WebViewHost.CoreWebView2 != null)
                {
                    WebViewHost.CoreWebView2.Navigate(e.Uri);
                }
            }
        }

        private void CoreWebView2_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                string uri = e.Request.Uri ?? string.Empty;

                // Block Google's floating callout promo widget ("Choose Chrome" / "Sign in to Google")
                if (uri.IndexOf("ogs.google.com/widget/callout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    uri.IndexOf("/widget/callout", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (WebViewHost.CoreWebView2 != null)
                    {
                        e.Response = WebViewHost.CoreWebView2.Environment.CreateWebResourceResponse(
                            null, 204, "No Content", "");
                    }
                    return;
                }

                // Strip Edge token from User-Agent & Sec-CH-UA headers ONLY on Google domains
                if (e.Request.Headers.Contains("User-Agent"))
                {
                    string ua = e.Request.Headers.GetHeader("User-Agent");
                    if (!string.IsNullOrEmpty(ua) && ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase))
                    {
                        e.Request.Headers.SetHeader("User-Agent", Regex.Replace(ua, @"\s+Edg/\S+", ""));
                    }
                }

                // Replace Microsoft Edge in Sec-CH-UA client hints so Google stops showing Chrome download nags
                if (e.Request.Headers.Contains("Sec-CH-UA"))
                {
                    string chUa = e.Request.Headers.GetHeader("Sec-CH-UA");
                    if (!string.IsNullOrEmpty(chUa) && chUa.Contains("Microsoft Edge", StringComparison.OrdinalIgnoreCase))
                    {
                        e.Request.Headers.SetHeader("Sec-CH-UA",
                            chUa.Replace("Microsoft Edge", "Google Chrome", StringComparison.OrdinalIgnoreCase));
                    }
                }

                if (e.Request.Headers.Contains("Sec-CH-UA-Full-Version-List"))
                {
                    string chUaFull = e.Request.Headers.GetHeader("Sec-CH-UA-Full-Version-List");
                    if (!string.IsNullOrEmpty(chUaFull) && chUaFull.Contains("Microsoft Edge", StringComparison.OrdinalIgnoreCase))
                    {
                        e.Request.Headers.SetHeader("Sec-CH-UA-Full-Version-List",
                            chUaFull.Replace("Microsoft Edge", "Google Chrome", StringComparison.OrdinalIgnoreCase));
                    }
                }
            }
            catch { }
        }

        private static string GetAntiPopupAndPromoScript()
        {
            return @"
(function() {
    // 0. Block Ctrl+S (Save Page As) shortcut on kiosk browser
    try {
        window.addEventListener('keydown', function(e) {
            if ((e.ctrlKey || e.metaKey) && (e.key === 's' || e.key === 'S')) {
                e.preventDefault();
                e.stopImmediatePropagation();
                return false;
            }
        }, true);
    } catch (e) {}

    // 1. Completely disable browser Notification API prompts
    try {
        if ('Notification' in window) {
            Object.defineProperty(Notification, 'permission', { get: () => 'denied', configurable: true });
            Notification.requestPermission = function(cb) {
                if (typeof cb === 'function') { try { cb('denied'); } catch(e) {} }
                return Promise.resolve('denied');
            };
        }
    } catch (e) {}

    // 2. Scope Chrome-identity masking & promo hiding STRICTLY to Google domains
    // (leaving ihg.com and all other websites with genuine untampered navigator.userAgentData)
    const host = (window.location.hostname || '').toLowerCase();
    const isGoogle = /(^|\.)google\.[a-z.]+$/.test(host);
    if (!isGoogle) return;

    // Mask Edge brand in navigator.userAgentData on Google only so Google stops showing 'Choose Chrome'
    try {
        if (navigator.userAgentData && Array.isArray(navigator.userAgentData.brands)) {
            const origUad = navigator.userAgentData;
            const patchedBrands = origUad.brands.map(b =>
                b && b.brand && b.brand.toLowerCase().includes('edge')
                    ? { brand: 'Google Chrome', version: b.version }
                    : b
            );
            const patchedUad = {
                brands: patchedBrands,
                mobile: origUad.mobile,
                platform: origUad.platform,
                getHighEntropyValues: function(hints) {
                    return origUad.getHighEntropyValues(hints).then(v => {
                        if (v && Array.isArray(v.brands)) {
                            v.brands = v.brands.map(b => b && b.brand && b.brand.toLowerCase().includes('edge')
                                ? { brand: 'Google Chrome', version: b.version } : b);
                        }
                        if (v && Array.isArray(v.fullVersionList)) {
                            v.fullVersionList = v.fullVersionList.map(b => b && b.brand && b.brand.toLowerCase().includes('edge')
                                ? { brand: 'Google Chrome', version: b.version } : b);
                        }
                        return v;
                    });
                },
                toJSON: function() {
                    return { brands: patchedBrands, mobile: origUad.mobile, platform: origUad.platform };
                }
            };
            Object.defineProperty(navigator, 'userAgentData', { get: () => patchedUad, configurable: true });
        }
    } catch (e) {}

    // 3. Hide Google 'Choose Chrome' / callout promo popups on Google domains

    const promoPhrases = [
        'choose chrome',
        'the browser built by google',
        'download chrome',
        ""don't use chrome"",
        'switch to chrome',
        'try a fast, secure browser'
    ];

    function injectPromoCss() {
        if (document.getElementById('kioskbiz-anti-promo-style')) return;
        const target = document.head || document.documentElement;
        if (!target) return;
        const style = document.createElement('style');
        style.id = 'kioskbiz-anti-promo-style';
        style.textContent = `
            iframe[name=""callout""],
            iframe[src*=""widget/callout""],
            iframe[src*=""ogs.google.com/widget/callout""],
            div[data-promo-id],
            mobile-promo,
            [aria-label*=""Choose Chrome"" i],
            [aria-label*=""Get Chrome"" i],
            [aria-label*=""Download Chrome"" i] {
                display: none !important;
                visibility: hidden !important;
                opacity: 0 !important;
                pointer-events: none !important;
                height: 0 !important;
                overflow: hidden !important;
            }
        `;
        target.appendChild(style);
    }

    function isInsideSearchResultsOrSearchForm(el) {
        if (!el || !el.closest) return false;
        if (el.closest('#search, #rso, #center_col')) return true;
        const f = el.closest('form');
        if (f && f.querySelector('textarea[name=""q""], input[name=""q""]')) return true;
        return false;
    }

    function hidePromoRootFromElement(el) {
        if (!el || isInsideSearchResultsOrSearchForm(el)) return;
        let card = el;
        while (card.parentElement && card.parentElement !== document.body && card.parentElement !== document.documentElement) {
            const parent = card.parentElement;
            if (parent.querySelector('textarea[name=""q""], input[name=""q""], #searchform, #search, #rso')) {
                break;
            }
            card = parent;
        }
        if (card && card !== document.body && card !== document.documentElement) {
            card.style.setProperty('display', 'none', 'important');
            card.style.setProperty('visibility', 'hidden', 'important');
        }
    }

    function scanRoot(root) {
        if (!root || !root.querySelectorAll) return;

        // Hide callout iframes
        root.querySelectorAll('iframe[name=""callout""], iframe[src*=""callout""]').forEach(el => {
            el.style.setProperty('display', 'none', 'important');
        });

        // Scan dialogs, links, buttons, headings, and promo containers (including inside <form> promo cards with checkboxes!)
        const nodes = root.querySelectorAll('div[role=""dialog""], g-dialog, mobile-promo, [data-promo-id], a[href*=""chrome""], button, [role=""button""], h1, h2, h3, div, span, p');
        for (const el of nodes) {
            // Check shadow DOMs too
            if (el.shadowRoot) scanRoot(el.shadowRoot);

            if (el.style && el.style.display === 'none') continue;
            if (isInsideSearchResultsOrSearchForm(el)) continue;

            // Only check leaf/small text elements so we match the actual promo card, never large page wrappers
            if (el.children && el.children.length > 6) continue;
            const txt = (el.textContent || el.getAttribute?.('aria-label') || '').trim().toLowerCase();
            if (!txt || txt.length > 300) continue;

            if (promoPhrases.some(p => txt.includes(p))) {
                hidePromoRootFromElement(el);
            }
        }
    }

    function hideGooglePromos() {
        injectPromoCss();
        if (!document.body) return;

        // If inside an embedded callout promo iframe, hide the whole frame immediately
        if (window.self !== window.top) {
            const frameText = (document.body.innerText || document.body.textContent || '').toLowerCase();
            if (promoPhrases.some(p => frameText.includes(p))) {
                document.documentElement.style.setProperty('display', 'none', 'important');
                return;
            }
        }

        scanRoot(document);
    }

    window.__kioskHideGooglePromos = hideGooglePromos;

    function bootObserver() {
        hideGooglePromos();
        try {
            const target = document.body || document.documentElement;
            if (target && !window.__kioskPromoObserverStarted) {
                window.__kioskPromoObserverStarted = true;
                const observer = new MutationObserver(() => hideGooglePromos());
                observer.observe(target, { childList: true, subtree: true });
            }
        } catch (e) {}

        // Also run a short timed sweep for async-injected Google promo cards
        let ticks = 0;
        const iv = setInterval(() => {
            hideGooglePromos();
            if (++ticks >= 25) clearInterval(iv);
        }, 400);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', bootObserver);
        window.addEventListener('load', hideGooglePromos);
    } else {
        bootObserver();
    }
})();
";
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
                SiteBlocked?.Invoke(this, (e.Uri, $"{filterResult.Reason} ({filterResult.BlockedRule})"));
                return;
            }

            TxtStatus.Text = $"Navigating to {e.Uri}...";
        }

        private void CoreWebView2_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
        {
            if (WebViewHost.CoreWebView2 != null)
            {
                string currentUrl = WebViewHost.CoreWebView2.Source;
                TxtUrl.Text = currentUrl;
                TxtStatus.Text = "Ready";
                CurrentUrlChanged?.Invoke(this, currentUrl);

                if (!string.IsNullOrWhiteSpace(currentUrl) &&
                    (currentUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     currentUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    if (_suppressNextHomeVisitLog &&
                        Uri.TryCreate(currentUrl, UriKind.Absolute, out var curUri) &&
                        Uri.TryCreate(_settings.HomePageUrl, UriKind.Absolute, out var homeUri) &&
                        curUri.Host.Equals(homeUri.Host, StringComparison.OrdinalIgnoreCase))
                    {
                        _suppressNextHomeVisitLog = false;
                        return;
                    }
                    _suppressNextHomeVisitLog = false;

                    var now = DateTime.UtcNow;
                    if (!currentUrl.Equals(_lastLoggedUrl, StringComparison.OrdinalIgnoreCase) ||
                        (now - _lastLoggedUrlUtc).TotalSeconds > 15)
                    {
                        _lastLoggedUrl = currentUrl;
                        _lastLoggedUrlUtc = now;
                        SiteVisited?.Invoke(this, currentUrl);
                    }
                }
            }
        }

        public void NavigateToUrl(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return;

            input = input.Trim();
            string targetUrl;
            string cleanInput = input.ToLowerInvariant();

            // Direct match for typing "g", "go", "goo", "goog", "google", "google.ca", "google.com", etc.
            if (cleanInput == "g" || cleanInput == "go" || cleanInput == "goo" || cleanInput == "goog" ||
                cleanInput == "google" || cleanInput == "google.ca" || cleanInput == "www.google.ca" ||
                cleanInput == "google.com" || cleanInput == "www.google.com")
            {
                targetUrl = "https://www.google.ca";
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
                // Treat as Google Canada Search query (e.g. typing "news", "weather", "hotel near me")
                targetUrl = "https://www.google.ca/search?q=" + Uri.EscapeDataString(input);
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

        private void CoreWebView2_DownloadStarting(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2DownloadStartingEventArgs e)
        {
            if (_settings.BlockBrowserDownloads)
            {
                e.Cancel = true;
                e.Handled = true;
                string dlUri = e.DownloadOperation?.Uri ?? e.ResultFilePath ?? "Unknown file";
                DownloadBlocked?.Invoke(this, dlUri);
                Dispatcher.Invoke(() =>
                {
                    TxtStatus.Text = "Downloads are disabled on this kiosk for security.";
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
                    PrintRequested?.Invoke(this, WebViewHost.CoreWebView2.Source ?? string.Empty);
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
                    // Clear ALL browser profile data (history, cookies, cache, service workers, IndexedDB, local storage)
                    await WebViewHost.CoreWebView2.Profile.ClearBrowsingDataAsync(
                        CoreWebView2BrowsingDataKinds.AllProfile);

                    _suppressNextHomeVisitLog = true;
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
