using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    public class HeartbeatPayload
    {
        public string kioskId { get; set; } = string.Empty;
        public string kioskName { get; set; } = string.Empty;
        public string machineName { get; set; } = Environment.MachineName;
        public string hotelName { get; set; } = string.Empty;
        public string loggedInUser { get; set; } = Environment.UserName;
        public string localIp { get; set; } = string.Empty;
        public bool lockdownEnabled { get; set; }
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
        public string version { get; set; } = "2.1.0";
        public string? screenshotBase64 { get; set; }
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
        private readonly System.Timers.Timer _heartbeatTimer;
        private readonly System.Timers.Timer _liveViewTimer;
        private AppSettings _settings;
        private string _currentActiveUrl = string.Empty;
        private string _activeTab = "Web Browser";
        private bool _isScreenSaverActive = false;
        private DateTime _liveViewActiveUntilUtc = DateTime.MinValue;
        private int _heartbeatInFlight = 0;
        private int _screenUploadInFlight = 0;

        public string LastConnectionStatus { get; private set; } = "Not connected yet";
        public DateTime? LastSuccessfulSyncUtc { get; private set; }

        public event EventHandler<string>? RemoteCommandReceived;
        public event EventHandler<string>? RemoteNavigateRequested;
        public event EventHandler<AppSettings>? RemoteConfigReceived;

        public CentralManagementService(AppSettings settings)
        {
            _settings = settings ?? new AppSettings();

            _heartbeatTimer = new System.Timers.Timer(GetEffectiveIntervalMs(_settings));
            _heartbeatTimer.Elapsed += async (s, e) => await SendHeartbeatAsync();
            _heartbeatTimer.AutoReset = true;

            // Optional on-demand Live View burst timer (1 frame every 3s while admin explicitly watches Live View)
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
            if (_settings.CentralSyncEnabled && !string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
            {
                _heartbeatTimer.Interval = GetEffectiveIntervalMs(_settings);
                _heartbeatTimer.Start();
                // Send 1 immediate check-in on startup or settings update (delayed briefly so UI finishes painting)
                Task.Run(async () =>
                {
                    await Task.Delay(2500);
                    await SendHeartbeatAsync();
                });
            }
            else
            {
                _heartbeatTimer.Stop();
                _liveViewTimer.Stop();
                LastConnectionStatus = "Sync disabled";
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

                // Include screen snapshot directly inside the single heartbeat request (saves 50% HTTP requests!)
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

                var payload = new HeartbeatPayload
                {
                    kioskId = _settings.KioskId,
                    kioskName = string.IsNullOrWhiteSpace(_settings.KioskDisplayName)
                        ? Environment.MachineName
                        : _settings.KioskDisplayName,
                    machineName = Environment.MachineName,
                    hotelName = _settings.HotelName,
                    loggedInUser = Environment.UserName,
                    localIp = GetLocalIPv4(),
                    lockdownEnabled = _settings.LockdownModeEnabled,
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
                    version = "2.1.0",
                    screenshotBase64 = screenshotBase64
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

                    var result = await response.Content.ReadFromJsonAsync<ServerResponse>();
                    if (result != null)
                    {
                        ProcessServerResponse(result);
                    }
                }
                else if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    LastConnectionStatus = "Invalid Connection Key";
                }
                else
                {
                    LastConnectionStatus = $"HTTP {(int)response.StatusCode}";
                }
            }
            catch (Exception ex)
            {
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
            // 1. Optional Live View burst (only if an admin explicitly requested live streaming while viewing)
            if (_settings.AllowRemoteLiveView && response.liveViewRequested)
            {
                _liveViewActiveUntilUtc = DateTime.UtcNow.AddSeconds(30);
                if (!_liveViewTimer.Enabled)
                {
                    _liveViewTimer.Start();
                }
            }

            // 2. Process Remote Command
            if (response.command.HasValue && response.command.Value.ValueKind == JsonValueKind.Object)
            {
                if (response.command.Value.TryGetProperty("action", out var actionProp))
                {
                    string action = actionProp.GetString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(action))
                    {
                        if (action.Equals("navigate", StringComparison.OrdinalIgnoreCase) &&
                            response.command.Value.TryGetProperty("value", out var urlProp) &&
                            !string.IsNullOrWhiteSpace(urlProp.GetString()))
                        {
                            RemoteNavigateRequested?.Invoke(this, urlProp.GetString()!);
                        }
                        else
                        {
                            RemoteCommandReceived?.Invoke(this, action);
                        }
                    }
                }
            }

            // 3. Process Remote Config Push (including changing SyncIntervalMinutes remotely!)
            if (response.configUpdate.HasValue && response.configUpdate.Value.ValueKind == JsonValueKind.Object)
            {
                try
                {
                    var updateObj = response.configUpdate.Value;
                    bool updated = false;

                    if (updateObj.TryGetProperty("syncIntervalMinutes", out var sim) && sim.TryGetInt32(out int newInterval) && newInterval >= 1 && newInterval <= 1440)
                    {
                        _settings.SyncIntervalMinutes = newInterval;
                        _heartbeatTimer.Interval = GetEffectiveIntervalMs(_settings);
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

                    if (updateObj.TryGetProperty("allowedApps", out var aa) && aa.ValueKind == JsonValueKind.Array)
                    {
                        var appsList = JsonSerializer.Deserialize<List<AllowedApp>>(aa.GetRawText());
                        if (appsList != null && appsList.Count > 0)
                        {
                            _settings.AllowedApps = appsList;
                            updated = true;
                        }
                    }

                    if (updateObj.TryGetProperty("blockedDomains", out var bd) && bd.ValueKind == JsonValueKind.Array)
                    {
                        var domains = new List<string>();
                        foreach (var elem in bd.EnumerateArray())
                        {
                            if (elem.GetString() is string s) domains.Add(s);
                        }
                        if (domains.Count > 0)
                        {
                            _settings.BlockedDomains = domains;
                            updated = true;
                        }
                    }

                    if (updateObj.TryGetProperty("blockedKeywords", out var bk) && bk.ValueKind == JsonValueKind.Array)
                    {
                        var keywords = new List<string>();
                        foreach (var elem in bk.EnumerateArray())
                        {
                            if (elem.GetString() is string s) keywords.Add(s);
                        }
                        if (keywords.Count > 0)
                        {
                            _settings.BlockedKeywords = keywords;
                            updated = true;
                        }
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

        public void Dispose()
        {
            _heartbeatTimer.Stop();
            _heartbeatTimer.Dispose();
            _liveViewTimer.Stop();
            _liveViewTimer.Dispose();
        }
    }
}
