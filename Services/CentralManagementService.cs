using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KioskBiz.Models;

namespace KioskBiz.Services
{
    public class UsageLogEntry
    {
        public string timestamp { get; set; } = DateTime.UtcNow.ToString("o");
        public string type { get; set; } = string.Empty; // session_start | session_end | site_visit | site_blocked | download_blocked | app_launch | print
        public string domain { get; set; } = string.Empty;
        public string detail { get; set; } = string.Empty;
        public int durationSeconds { get; set; } = 0;
    }

    public class HeartbeatPayload
    {
        public string kioskId { get; set; } = string.Empty;
        public string kioskName { get; set; } = string.Empty;
        public string machineName { get; set; } = Environment.MachineName;
        public string hotelName { get; set; } = string.Empty;
        public string logoImagePath { get; set; } = string.Empty;
        public string loggedInUser { get; set; } = Environment.UserName;
        public bool isAdminSession { get; set; }
        public string localIp { get; set; } = string.Empty;
        public bool lockdownEnabled { get; set; }
        public bool blockBrowserDownloads { get; set; } = true;
        public bool blockDriveAccess { get; set; } = true;
        public bool blockUsbStorage { get; set; }
        public bool autoResetDownloads { get; set; } = true;
        public bool maintenanceModeEnabled { get; set; }
        public string maintenanceMessage { get; set; } = string.Empty;
        public string designatedPrinterName { get; set; } = string.Empty;
        public bool showPrintDialog { get; set; } = true;
        public List<string> installedPrinters { get; set; } = new List<string>();
        public bool filterEnabled { get; set; } = true;
        public bool blockAdultContent { get; set; } = true;
        public List<string> blockedDomains { get; set; } = new List<string>();
        public List<string> blockedKeywords { get; set; } = new List<string>();
        public List<AllowedApp> allowedApps { get; set; } = new List<AllowedApp>();
        public bool screenSaverActive { get; set; }
        public bool allowRemoteLiveView { get; set; } = true;
        public int syncIntervalMinutes { get; set; } = 30;
        public string activeTab { get; set; } = "Web Browser";
        public string currentUrl { get; set; } = string.Empty;
        public string homePageUrl { get; set; } = string.Empty;
        public int idleTimeoutSeconds { get; set; } = 240;
        public bool enableScreenSaver { get; set; } = true;
        public int uptimeMinutes { get; set; }
        public int memoryUsageMb { get; set; }
        public string version { get; set; } = "2.6.4";
        public string? screenshotBase64 { get; set; }
        public List<UsageLogEntry>? usageLogs { get; set; }
    }

    public class ServerResponse
    {
        public bool success { get; set; }
        public JsonElement? command { get; set; }
        public JsonElement? configUpdate { get; set; }
        public bool liveViewRequested { get; set; }
        public bool thumbnailRequested { get; set; }
    }

    public class CentralManagementService : IDisposable
    {
        private static readonly HttpClient HttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly HttpClient SseHttpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        private readonly System.Timers.Timer _heartbeatTimer;
        private readonly System.Timers.Timer _liveViewTimer;
        private AppSettings _settings;
        private string _currentActiveUrl = string.Empty;
        private string _activeTab = "Web Browser";
        private bool _isScreenSaverActive = false;
        private DateTime _liveViewActiveUntilUtc = DateTime.MinValue;
        private int _heartbeatInFlight = 0;
        private int _screenUploadInFlight = 0;
        private int _usageFlushInFlight = 0;
        private DateTime _lastSseActivityUtc = DateTime.MinValue;
        private readonly object _usageLock = new object();
        private readonly List<UsageLogEntry> _pendingUsageLogs = new List<UsageLogEntry>();
        private CancellationTokenSource? _sseCts;

        public string LastConnectionStatus { get; private set; } = "Not connected yet";
        public DateTime? LastSuccessfulSyncUtc { get; private set; }

        public event EventHandler<string>? RemoteCommandReceived;
        public event EventHandler<string>? RemoteNavigateRequested;
        public event EventHandler<AppSettings>? RemoteConfigReceived;
        public event EventHandler<(string Version, string Sha256)>? RemoteSelfUpdateRequested;

        public CentralManagementService(AppSettings settings)
        {
            _settings = settings ?? new AppSettings();

            _heartbeatTimer = new System.Timers.Timer(GetEffectiveIntervalMs(_settings));
            _heartbeatTimer.Elapsed += async (s, e) => await SendHeartbeatAsync();
            _heartbeatTimer.AutoReset = true;

            _liveViewTimer = new System.Timers.Timer(3000);
            _liveViewTimer.Elapsed += async (s, e) => await LiveViewTickAsync();
            _liveViewTimer.AutoReset = true;
        }

        private static double GetEffectiveIntervalMs(AppSettings settings)
        {
            int minutes = settings?.SyncIntervalMinutes ?? 30;
            if (minutes < 1) minutes = 1;
            if (minutes > 1440) minutes = 1440;
            return minutes * 60.0 * 1000.0;
        }

        public void Start(AppSettings settings)
        {
            _settings = settings ?? new AppSettings();
            StopSseListener();

            if (_settings.CentralSyncEnabled && !string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
            {
                _heartbeatTimer.Interval = GetEffectiveIntervalMs(_settings);
                _heartbeatTimer.Start();

                // 1. Send initial check-in + snapshot shortly after launch
                Task.Run(async () =>
                {
                    await Task.Delay(2500);
                    await SendHeartbeatAsync();
                });

                // 2. Open lightweight persistent SSE stream (1 single HTTP connection for instant Live View & commands)
                StartSseListener();
            }
            else
            {
                _heartbeatTimer.Stop();
                _liveViewTimer.Stop();
                LastConnectionStatus = "Sync disabled";
            }
        }

        private void StartSseListener()
        {
            StopSseListener();
            _sseCts = new CancellationTokenSource();
            var token = _sseCts.Token;
            Task.Run(() => RunSseLoopAsync(token), token);
        }

        private void StopSseListener()
        {
            try
            {
                _sseCts?.Cancel();
                _sseCts?.Dispose();
            }
            catch { }
            _sseCts = null;
        }

        private async Task RunSseLoopAsync(CancellationToken token)
        {
            int backoffSeconds = 5;

            while (!token.IsCancellationRequested)
            {
                if (!_settings.CentralSyncEnabled || string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
                {
                    await Task.Delay(5000, token).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    string serverUrl = NormalizeServerUrl(_settings.CentralServerUrl);
                    string endpoint = $"{serverUrl}/api/kiosk/events?kioskId={Uri.EscapeDataString(_settings.KioskId)}";

                    using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    req.Headers.Add("ngrok-skip-browser-warning", "true");
                    if (!string.IsNullOrWhiteSpace(_settings.CentralApiKey))
                    {
                        req.Headers.Add("X-Kiosk-Key", _settings.CentralApiKey.Trim());
                    }

                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(20));

                    using var response = await SseHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, connectCts.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            LastConnectionStatus = "Invalid Connection Key";
                            backoffSeconds = 60;
                        }
                        await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), token).ConfigureAwait(false);
                        backoffSeconds = Math.Min(15, backoffSeconds * 2);
                        continue;
                    }

                    // Connected cleanly — reset backoff
                    backoffSeconds = 5;
                    _lastSseActivityUtc = DateTime.UtcNow;
                    LastConnectionStatus = "Connected (Instant Live Ready)";

                    using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var reader = new StreamReader(stream);

                    string currentEvent = string.Empty;
                    string currentData = string.Empty;

                    while (!token.IsCancellationRequested)
                    {
                        // Server sends ': keepalive' every 25s. If 75s pass with no bytes (silent NAT/ngrok drop),
                        // break out immediately and reconnect instead of hanging forever on a half-open socket.
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        readCts.CancelAfter(TimeSpan.FromSeconds(75));

                        string? line = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
                        if (line == null) break; // Stream closed by server/proxy; reconnect politely

                        _lastSseActivityUtc = DateTime.UtcNow;

                        if (line.Length == 0)
                        {
                            if (!string.IsNullOrEmpty(currentEvent))
                            {
                                HandleSseEvent(currentEvent, currentData);
                            }
                            currentEvent = string.Empty;
                            currentData = string.Empty;
                            continue;
                        }

                        if (line.StartsWith(":")) continue; // SSE keepalive comment

                        if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
                        {
                            currentEvent = line.Substring(6).Trim();
                        }
                        else if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        {
                            string chunk = line.Substring(5).Trim();
                            currentData = string.IsNullOrEmpty(currentData) ? chunk : currentData + "\n" + chunk;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CentralManagementService] SSE reconnect pending: {ex.Message}");
                }

                if (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), token).ConfigureAwait(false);
                        backoffSeconds = Math.Min(15, backoffSeconds + 5);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private void HandleSseEvent(string eventName, string jsonData)
        {
            try
            {
                if (eventName.Equals("capture_now", StringComparison.OrdinalIgnoreCase))
                {
                    if (_settings.AllowRemoteLiveView)
                    {
                        Task.Run(async () => await UploadScreenFrameAsync(maxWidth: 1280, quality: 60, mode: "live"));
                    }
                    return;
                }

                if (eventName.Equals("flush_usage", StringComparison.OrdinalIgnoreCase))
                {
                    Task.Run(async () => await FlushUsageLogsAsync());
                    return;
                }

                if (eventName.Equals("command", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(jsonData))
                {
                    using var doc = JsonDocument.Parse(jsonData);
                    ProcessCommandElement(doc.RootElement);
                    return;
                }

                if (eventName.Equals("config", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(jsonData))
                {
                    using var doc = JsonDocument.Parse(jsonData);
                    ApplyRemoteConfigElement(doc.RootElement);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CentralManagementService] Error handling SSE event '{eventName}': {ex.Message}");
            }
        }

        public void UpdateCurrentUrl(string url)
        {
            _currentActiveUrl = url ?? string.Empty;
        }

        public void UpdateKioskState(string activeTab, bool isScreenSaverActive)
        {
            if (!string.IsNullOrWhiteSpace(activeTab))
            {
                _activeTab = activeTab;
            }
            _isScreenSaverActive = isScreenSaverActive;
        }

        public static string ExtractDomainFromUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                string host = uri.Host.ToLowerInvariant();
                if (host.StartsWith("www.")) host = host.Substring(4);
                return host;
            }
            return string.Empty;
        }

        private static string SanitizeUrlForLog(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            string clean = url.Trim();
            if (Uri.TryCreate(clean, UriKind.Absolute, out var uri))
            {
                // Keep scheme + host + path (strips query tokens/sensitive form params for guest privacy)
                string basePart = $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}";
                return basePart.Length > 220 ? basePart.Substring(0, 220) + "..." : basePart;
            }
            return clean.Length > 220 ? clean.Substring(0, 220) + "..." : clean;
        }

        public void RecordUsageEvent(string type, string detail, string urlOrDomain = "", int durationSeconds = 0, bool flushSoon = false)
        {
            if (string.IsNullOrWhiteSpace(type)) return;

            string domain = string.Empty;
            if (!string.IsNullOrWhiteSpace(urlOrDomain))
            {
                domain = urlOrDomain.Contains("://") ? ExtractDomainFromUrl(urlOrDomain) : urlOrDomain.Trim().ToLowerInvariant();
            }

            string cleanDetail = (detail ?? string.Empty).Trim();
            if (type == "site_visit" || type == "site_blocked" || type == "download_blocked" || type == "print")
            {
                if (cleanDetail.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    cleanDetail.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    cleanDetail = SanitizeUrlForLog(cleanDetail);
                }
            }
            if (cleanDetail.Length > 240) cleanDetail = cleanDetail.Substring(0, 240) + "...";

            int count;
            lock (_usageLock)
            {
                _pendingUsageLogs.Add(new UsageLogEntry
                {
                    timestamp = DateTime.UtcNow.ToString("o"),
                    type = type,
                    domain = domain,
                    detail = cleanDetail,
                    durationSeconds = Math.Max(0, durationSeconds)
                });

                if (_pendingUsageLogs.Count > 300)
                {
                    _pendingUsageLogs.RemoveRange(0, _pendingUsageLogs.Count - 300);
                }
                count = _pendingUsageLogs.Count;
            }

            if (flushSoon || count >= 25)
            {
                Task.Run(async () => await FlushUsageLogsAsync());
            }
        }

        private List<UsageLogEntry> TakePendingUsageLogs()
        {
            lock (_usageLock)
            {
                if (_pendingUsageLogs.Count == 0) return new List<UsageLogEntry>();
                var batch = new List<UsageLogEntry>(_pendingUsageLogs);
                _pendingUsageLogs.Clear();
                return batch;
            }
        }

        private void RestorePendingUsageLogs(List<UsageLogEntry> batch)
        {
            if (batch == null || batch.Count == 0) return;
            lock (_usageLock)
            {
                _pendingUsageLogs.InsertRange(0, batch);
                if (_pendingUsageLogs.Count > 300)
                {
                    _pendingUsageLogs.RemoveRange(0, _pendingUsageLogs.Count - 300);
                }
            }
        }

        public async Task FlushUsageLogsAsync()
        {
            if (!_settings.CentralSyncEnabled || string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
                return;

            if (Interlocked.CompareExchange(ref _usageFlushInFlight, 1, 0) != 0)
                return;

            List<UsageLogEntry> batch = TakePendingUsageLogs();
            if (batch.Count == 0)
            {
                Interlocked.Exchange(ref _usageFlushInFlight, 0);
                return;
            }

            try
            {
                string serverUrl = NormalizeServerUrl(_settings.CentralServerUrl);
                string endpoint = $"{serverUrl}/api/kiosk/usage";

                var payload = new
                {
                    kioskId = _settings.KioskId,
                    kioskName = string.IsNullOrWhiteSpace(_settings.KioskDisplayName)
                        ? Environment.MachineName
                        : _settings.KioskDisplayName,
                    hotelName = _settings.HotelName,
                    logs = batch
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = JsonContent.Create(payload)
                };
                request.Headers.Add("ngrok-skip-browser-warning", "true");
                if (!string.IsNullOrWhiteSpace(_settings.CentralApiKey))
                {
                    request.Headers.Add("X-Kiosk-Key", _settings.CentralApiKey.Trim());
                }

                using var res = await HttpClient.SendAsync(request);
                if (!res.IsSuccessStatusCode)
                {
                    RestorePendingUsageLogs(batch);
                }
            }
            catch
            {
                RestorePendingUsageLogs(batch);
            }
            finally
            {
                Interlocked.Exchange(ref _usageFlushInFlight, 0);
            }
        }

        public static string NormalizeServerUrl(string rawUrl)
        {
            string url = (rawUrl ?? string.Empty).Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "http://" + url;
            }
            return url;
        }

        public static async Task<(bool Success, string Message)> TestConnectionAsync(string rawServerUrl, string apiKey)
        {
            string serverUrl = NormalizeServerUrl(rawServerUrl);
            if (string.IsNullOrWhiteSpace(serverUrl))
            {
                return (false, "Please enter a Portal Server URL first (e.g. https://wish-lumpish-gloater.ngrok-free.dev).");
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{serverUrl}/api/kiosk/ping");
                req.Headers.Add("ngrok-skip-browser-warning", "true");
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Add("X-Kiosk-Key", apiKey.Trim());
                }

                using var res = await HttpClient.SendAsync(req);
                if (res.IsSuccessStatusCode)
                {
                    return (true, $"Successfully connected to KioskBiz Monitoring Portal!\nServer: {serverUrl}");
                }
                if (res.StatusCode == HttpStatusCode.Unauthorized || res.StatusCode == HttpStatusCode.Forbidden)
                {
                    return (false, "Server reached, but the Portal Connection Key was rejected (401 Unauthorized).\nPlease verify the Connection Key matches the portal.");
                }
                return (false, $"Portal returned HTTP {(int)res.StatusCode} ({res.ReasonPhrase}).");
            }
            catch (Exception ex)
            {
                return (false, $"Could not reach portal at {serverUrl}:\n{ex.Message}");
            }
        }

        private static string GetLocalIPv4()
        {
            try
            {
                var host = Dns.GetHostEntry(Dns.GetHostName());
                var ip = host.AddressList.FirstOrDefault(a =>
                    a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
                return ip?.ToString() ?? "127.0.0.1";
            }
            catch
            {
                return "127.0.0.1";
            }
        }

        private async Task SendHeartbeatAsync()
        {
            if (!_settings.CentralSyncEnabled || string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
                return;

            if (Interlocked.CompareExchange(ref _heartbeatInFlight, 1, 0) != 0)
                return;

            List<UsageLogEntry>? usageBatch = null;
            try
            {
                string serverUrl = NormalizeServerUrl(_settings.CentralServerUrl);
                string endpoint = $"{serverUrl}/api/kiosk/heartbeat";

                int memoryMb = 0;
                try
                {
                    using var proc = Process.GetCurrentProcess();
                    memoryMb = (int)(proc.WorkingSet64 / (1024 * 1024));
                }
                catch { }

                string? screenshotBase64 = null;
                if (_settings.AllowRemoteLiveView)
                {
                    byte[]? jpg = ScreenCaptureHelper.CaptureScreenJpeg(maxWidth: 1024, jpegQuality: 52);
                    if (jpg != null && jpg.Length > 0)
                    {
                        screenshotBase64 = Convert.ToBase64String(jpg);
                    }
                }

                int intervalMinutes = Math.Clamp(_settings.SyncIntervalMinutes <= 0 ? 30 : _settings.SyncIntervalMinutes, 1, 1440);

                List<string> installedPrinters = new List<string>();
                try
                {
                    var printerSvc = new PrinterService();
                    installedPrinters = printerSvc.GetInstalledPrinters().Select(p => p.Name).ToList();
                }
                catch { }

                bool isAdminSession = DriveSecurityHelper.IsAdminUserLoggedOn();
                bool usbBlockedActual = UsbSecurityHelper.IsUsbStorageBlocked();
                usageBatch = TakePendingUsageLogs();

                var payload = new HeartbeatPayload
                {
                    kioskId = _settings.KioskId,
                    kioskName = string.IsNullOrWhiteSpace(_settings.KioskDisplayName)
                        ? Environment.MachineName
                        : _settings.KioskDisplayName,
                    machineName = Environment.MachineName,
                    hotelName = _settings.HotelName,
                    logoImagePath = _settings.LogoImagePath ?? string.Empty,
                    loggedInUser = Environment.UserName,
                    isAdminSession = isAdminSession,
                    localIp = GetLocalIPv4(),
                    lockdownEnabled = _settings.LockdownModeEnabled,
                    blockBrowserDownloads = _settings.BlockBrowserDownloads,
                    blockDriveAccess = _settings.BlockDriveAccess,
                    blockUsbStorage = usbBlockedActual || _settings.BlockUsbStorage,
                    autoResetDownloads = _settings.AutoResetDownloads,
                    maintenanceModeEnabled = _settings.MaintenanceModeEnabled,
                    maintenanceMessage = _settings.MaintenanceMessage ?? string.Empty,
                    designatedPrinterName = _settings.DesignatedPrinterName ?? string.Empty,
                    showPrintDialog = _settings.ShowPrintDialog,
                    installedPrinters = installedPrinters,
                    filterEnabled = _settings.FilterEnabled,
                    blockAdultContent = _settings.BlockAdultContent,
                    blockedDomains = _settings.BlockedDomains ?? new List<string>(),
                    blockedKeywords = _settings.BlockedKeywords ?? new List<string>(),
                    allowedApps = _settings.AllowedApps ?? new List<AllowedApp>(),
                    screenSaverActive = _isScreenSaverActive,
                    allowRemoteLiveView = _settings.AllowRemoteLiveView,
                    syncIntervalMinutes = intervalMinutes,
                    activeTab = _activeTab,
                    currentUrl = _currentActiveUrl,
                    homePageUrl = _settings.HomePageUrl,
                    idleTimeoutSeconds = _settings.IdleTimeoutSeconds,
                    enableScreenSaver = _settings.EnableScreenSaver,
                    uptimeMinutes = (int)(Environment.TickCount64 / 60000),
                    memoryUsageMb = memoryMb,
                    version = "2.6.4",
                    screenshotBase64 = screenshotBase64,
                    usageLogs = usageBatch.Count > 0 ? usageBatch : null
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = JsonContent.Create(payload)
                };
                request.Headers.Add("ngrok-skip-browser-warning", "true");
                if (!string.IsNullOrWhiteSpace(_settings.CentralApiKey))
                {
                    request.Headers.Add("X-Kiosk-Key", _settings.CentralApiKey.Trim());
                }

                using var response = await HttpClient.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    LastSuccessfulSyncUtc = DateTime.UtcNow;
                    LastConnectionStatus = "Connected";

                    // Self-heal SSE stream if no keepalive was received for > 90s
                    if ((DateTime.UtcNow - _lastSseActivityUtc).TotalSeconds > 90)
                    {
                        StartSseListener();
                    }

                    var result = await response.Content.ReadFromJsonAsync<ServerResponse>();
                    if (result != null)
                    {
                        ProcessServerResponse(result);
                    }
                }
                else
                {
                    RestorePendingUsageLogs(usageBatch);
                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        LastConnectionStatus = "Invalid Connection Key";
                    }
                    else
                    {
                        LastConnectionStatus = $"HTTP {(int)response.StatusCode}";
                    }
                }
            }
            catch (Exception ex)
            {
                if (usageBatch != null && usageBatch.Count > 0)
                {
                    RestorePendingUsageLogs(usageBatch);
                }
                LastConnectionStatus = "Offline";
                Debug.WriteLine($"[CentralManagementService] Sync error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _heartbeatInFlight, 0);
            }
        }

        private void ProcessServerResponse(ServerResponse response)
        {
            if (_settings.AllowRemoteLiveView && response.liveViewRequested)
            {
                _liveViewActiveUntilUtc = DateTime.UtcNow.AddSeconds(30);
                if (!_liveViewTimer.Enabled)
                {
                    _liveViewTimer.Start();
                }
            }

            if (response.command.HasValue && response.command.Value.ValueKind == JsonValueKind.Object)
            {
                ProcessCommandElement(response.command.Value);
            }

            if (response.configUpdate.HasValue && response.configUpdate.Value.ValueKind == JsonValueKind.Object)
            {
                ApplyRemoteConfigElement(response.configUpdate.Value);
            }
        }

        private void ProcessCommandElement(JsonElement cmdEl)
        {
            if (cmdEl.TryGetProperty("action", out var actionProp))
            {
                string action = actionProp.GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(action))
                {
                    if (action.Equals("navigate", StringComparison.OrdinalIgnoreCase) &&
                        cmdEl.TryGetProperty("value", out var urlProp) &&
                        !string.IsNullOrWhiteSpace(urlProp.GetString()))
                    {
                        RemoteNavigateRequested?.Invoke(this, urlProp.GetString()!);
                    }
                    else if (action.Equals("self_update", StringComparison.OrdinalIgnoreCase))
                    {
                        string ver = cmdEl.TryGetProperty("version", out var vProp) ? (vProp.GetString() ?? string.Empty) : string.Empty;
                        string sha = cmdEl.TryGetProperty("sha256", out var sProp) ? (sProp.GetString() ?? string.Empty) : string.Empty;
                        RemoteSelfUpdateRequested?.Invoke(this, (ver, sha));
                    }
                    else
                    {
                        RemoteCommandReceived?.Invoke(this, action);
                    }
                }
            }
        }

        private void ApplyRemoteConfigElement(JsonElement updateObj)
        {
            try
            {
                bool updated = false;

                if (updateObj.TryGetProperty("syncIntervalMinutes", out var sim) && sim.TryGetInt32(out int newInterval) && newInterval >= 1 && newInterval <= 1440)
                {
                    _settings.SyncIntervalMinutes = newInterval;
                    _heartbeatTimer.Interval = GetEffectiveIntervalMs(_settings);
                    updated = true;
                }

                if (updateObj.TryGetProperty("allowRemoteLiveView", out var arlv) &&
                    (arlv.ValueKind == JsonValueKind.True || arlv.ValueKind == JsonValueKind.False))
                {
                    _settings.AllowRemoteLiveView = arlv.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("kioskDisplayName", out var kn) && !string.IsNullOrWhiteSpace(kn.GetString()))
                {
                    _settings.KioskDisplayName = kn.GetString()!.Trim();
                    updated = true;
                }

                if (updateObj.TryGetProperty("hotelName", out var hn) && !string.IsNullOrWhiteSpace(hn.GetString()))
                {
                    _settings.HotelName = hn.GetString()!.Trim();
                    updated = true;
                }

                if (updateObj.TryGetProperty("logoImagePath", out var lip) && lip.ValueKind == JsonValueKind.String)
                {
                    _settings.LogoImagePath = (lip.GetString() ?? string.Empty).Trim();
                    updated = true;
                }

                if (updateObj.TryGetProperty("adminPassword", out var ap) && !string.IsNullOrWhiteSpace(ap.GetString()))
                {
                    _settings.AdminPassword = ap.GetString()!.Trim();
                    updated = true;
                }

                if (updateObj.TryGetProperty("homePageUrl", out var hp) && !string.IsNullOrWhiteSpace(hp.GetString()))
                {
                    _settings.HomePageUrl = hp.GetString()!.Trim();
                    updated = true;
                }

                if (updateObj.TryGetProperty("lockdownModeEnabled", out var lm) &&
                    (lm.ValueKind == JsonValueKind.True || lm.ValueKind == JsonValueKind.False))
                {
                    _settings.LockdownModeEnabled = lm.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("blockBrowserDownloads", out var bbd) &&
                    (bbd.ValueKind == JsonValueKind.True || bbd.ValueKind == JsonValueKind.False))
                {
                    _settings.BlockBrowserDownloads = bbd.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("blockDriveAccess", out var bda) &&
                    (bda.ValueKind == JsonValueKind.True || bda.ValueKind == JsonValueKind.False))
                {
                    _settings.BlockDriveAccess = bda.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("blockUsbStorage", out var bus) &&
                    (bus.ValueKind == JsonValueKind.True || bus.ValueKind == JsonValueKind.False))
                {
                    _settings.BlockUsbStorage = bus.GetBoolean();
                    UsbSecurityHelper.SetUsbStorageBlocked(_settings.BlockUsbStorage, out _);
                    updated = true;
                }

                if (updateObj.TryGetProperty("autoResetDownloads", out var ard) &&
                    (ard.ValueKind == JsonValueKind.True || ard.ValueKind == JsonValueKind.False))
                {
                    _settings.AutoResetDownloads = ard.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("maintenanceModeEnabled", out var mme) &&
                    (mme.ValueKind == JsonValueKind.True || mme.ValueKind == JsonValueKind.False))
                {
                    _settings.MaintenanceModeEnabled = mme.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("maintenanceMessage", out var mm) && mm.ValueKind == JsonValueKind.String)
                {
                    string msg = (mm.GetString() ?? string.Empty).Trim();
                    _settings.MaintenanceMessage = string.IsNullOrWhiteSpace(msg)
                        ? "Maintenance Mode. Not currently available. Sorry for Inconvenience."
                        : msg;
                    updated = true;
                }

                if (updateObj.TryGetProperty("designatedPrinterName", out var dpn) && dpn.ValueKind == JsonValueKind.String)
                {
                    _settings.DesignatedPrinterName = (dpn.GetString() ?? string.Empty).Trim();
                    updated = true;
                }

                if (updateObj.TryGetProperty("showPrintDialog", out var spd) &&
                    (spd.ValueKind == JsonValueKind.True || spd.ValueKind == JsonValueKind.False))
                {
                    _settings.ShowPrintDialog = spd.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("enableScreenSaver", out var ess) &&
                    (ess.ValueKind == JsonValueKind.True || ess.ValueKind == JsonValueKind.False))
                {
                    _settings.EnableScreenSaver = ess.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("idleTimeoutSeconds", out var its) && its.TryGetInt32(out int sec) && sec >= 15)
                {
                    _settings.IdleTimeoutSeconds = sec;
                    _settings.IdleTimeoutMinutes = (int)Math.Ceiling(sec / 60.0);
                    updated = true;
                }

                if (updateObj.TryGetProperty("filterEnabled", out var fe) &&
                    (fe.ValueKind == JsonValueKind.True || fe.ValueKind == JsonValueKind.False))
                {
                    _settings.FilterEnabled = fe.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("blockAdultContent", out var bac) &&
                    (bac.ValueKind == JsonValueKind.True || bac.ValueKind == JsonValueKind.False))
                {
                    _settings.BlockAdultContent = bac.GetBoolean();
                    updated = true;
                }

                if (updateObj.TryGetProperty("allowedApps", out var aa) && aa.ValueKind == JsonValueKind.Array)
                {
                    var deserializeOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    var appsList = JsonSerializer.Deserialize<List<AllowedApp>>(aa.GetRawText(), deserializeOpts);
                    if (appsList != null)
                    {
                        foreach (var a in appsList)
                        {
                            if (string.IsNullOrWhiteSpace(a.Id)) a.Id = Guid.NewGuid().ToString();
                            if (string.IsNullOrWhiteSpace(a.Category)) a.Category = "General";
                        }
                        _settings.AllowedApps = appsList;
                        updated = true;
                    }
                }

                if (updateObj.TryGetProperty("blockedDomains", out var bd) && bd.ValueKind == JsonValueKind.Array)
                {
                    var domains = new List<string>();
                    foreach (var elem in bd.EnumerateArray())
                    {
                        string? s = elem.GetString()?.Trim().ToLowerInvariant();
                        if (!string.IsNullOrWhiteSpace(s) && !domains.Contains(s)) domains.Add(s);
                    }
                    _settings.BlockedDomains = domains;
                    updated = true;
                }

                if (updateObj.TryGetProperty("blockedKeywords", out var bk) && bk.ValueKind == JsonValueKind.Array)
                {
                    var keywords = new List<string>();
                    foreach (var elem in bk.EnumerateArray())
                    {
                        string? s = elem.GetString()?.Trim().ToLowerInvariant();
                        if (!string.IsNullOrWhiteSpace(s) && !keywords.Contains(s)) keywords.Add(s);
                    }
                    _settings.BlockedKeywords = keywords;
                    updated = true;
                }

                if (updated)
                {
                    RemoteConfigReceived?.Invoke(this, _settings);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error processing remote config update: {ex.Message}");
            }
        }

        private async Task LiveViewTickAsync()
        {
            if (!_settings.AllowRemoteLiveView || !_settings.CentralSyncEnabled || DateTime.UtcNow > _liveViewActiveUntilUtc)
            {
                _liveViewTimer.Stop();
                return;
            }

            await UploadScreenFrameAsync(maxWidth: 1024, quality: 55, mode: "live");
        }

        private async Task UploadScreenFrameAsync(int maxWidth, int quality, string mode)
        {
            if (!_settings.AllowRemoteLiveView || string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
                return;

            if (Interlocked.CompareExchange(ref _screenUploadInFlight, 1, 0) != 0)
                return;

            try
            {
                byte[]? jpegBytes = ScreenCaptureHelper.CaptureScreenJpeg(maxWidth, quality);
                if (jpegBytes == null || jpegBytes.Length == 0) return;

                string serverUrl = NormalizeServerUrl(_settings.CentralServerUrl);
                string endpoint = $"{serverUrl}/api/kiosk/screen?kioskId={Uri.EscapeDataString(_settings.KioskId)}&mode={Uri.EscapeDataString(mode)}";

                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new ByteArrayContent(jpegBytes)
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                request.Headers.Add("ngrok-skip-browser-warning", "true");
                if (!string.IsNullOrWhiteSpace(_settings.CentralApiKey))
                {
                    request.Headers.Add("X-Kiosk-Key", _settings.CentralApiKey.Trim());
                }

                using var res = await HttpClient.SendAsync(request);
                if (res.StatusCode == HttpStatusCode.NoContent && mode == "live")
                {
                    _liveViewActiveUntilUtc = DateTime.MinValue;
                    _liveViewTimer.Stop();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CentralManagementService] Screen upload error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _screenUploadInFlight, 0);
            }
        }

        public async Task ReportUpdateStatusAsync(string status, string message)
        {
            if (!_settings.CentralSyncEnabled || string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
                return;

            try
            {
                string serverUrl = NormalizeServerUrl(_settings.CentralServerUrl);
                var payload = new
                {
                    kioskId = _settings.KioskId,
                    kioskName = string.IsNullOrWhiteSpace(_settings.KioskDisplayName)
                        ? Environment.MachineName
                        : _settings.KioskDisplayName,
                    status = status ?? string.Empty,
                    message = message ?? string.Empty,
                    version = "2.6.4"
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl}/api/kiosk/update-status")
                {
                    Content = JsonContent.Create(payload)
                };
                req.Headers.Add("ngrok-skip-browser-warning", "true");
                if (!string.IsNullOrWhiteSpace(_settings.CentralApiKey))
                {
                    req.Headers.Add("X-Kiosk-Key", _settings.CentralApiKey.Trim());
                }
                using var _ = await HttpClient.SendAsync(req);
            }
            catch { }
        }

        public void Dispose()
        {
            StopSseListener();
            _heartbeatTimer.Stop();
            _heartbeatTimer.Dispose();
            _liveViewTimer.Stop();
            _liveViewTimer.Dispose();
        }
    }
}
