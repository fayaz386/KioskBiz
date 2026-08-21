using System;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Collections.Generic;
using KioskBiz.Models;

namespace KioskBiz.Services
{
    public class HeartbeatPayload
    {
        public string kioskId { get; set; } = string.Empty;
        public string machineName { get; set; } = Environment.MachineName;
        public string hotelName { get; set; } = string.Empty;
        public string ipAddress { get; set; } = "127.0.0.1";
        public bool lockdownEnabled { get; set; }
        public string currentUrl { get; set; } = string.Empty;
        public string version { get; set; } = "1.0.0";
    }

    public class ServerResponse
    {
        public bool success { get; set; }
        public JsonElement? command { get; set; }
        public JsonElement? configUpdate { get; set; }
    }

    public class CentralManagementService : IDisposable
    {
        private static readonly HttpClient HttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        private readonly System.Timers.Timer _timer;
        private AppSettings _settings;
        private string _currentActiveUrl = string.Empty;

        public event EventHandler<string>? RemoteCommandReceived;
        public event EventHandler<AppSettings>? RemoteConfigReceived;

        public CentralManagementService(AppSettings settings)
        {
            _settings = settings ?? new AppSettings();

            _timer = new System.Timers.Timer(10000);
            _timer.Elapsed += async (s, e) => await SendHeartbeatAsync();
            _timer.AutoReset = true;
        }

        public void Start(AppSettings settings)
        {
            _settings = settings ?? new AppSettings();
            if (_settings.CentralSyncEnabled && !string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
            {
                _timer.Start();
                Task.Run(async () => await SendHeartbeatAsync());
            }
            else
            {
                _timer.Stop();
            }
        }

        public void UpdateCurrentUrl(string url)
        {
            _currentActiveUrl = url ?? string.Empty;
        }

        private async Task SendHeartbeatAsync()
        {
            if (!_settings.CentralSyncEnabled || string.IsNullOrWhiteSpace(_settings.CentralServerUrl))
                return;

            try
            {
                string serverUrl = _settings.CentralServerUrl.TrimEnd('/').Replace("localhost", "127.0.0.1");
                string endpoint = $"{serverUrl}/api/kiosk/heartbeat";

                var payload = new HeartbeatPayload
                {
                    kioskId = _settings.KioskId,
                    machineName = Environment.MachineName,
                    hotelName = _settings.HotelName,
                    lockdownEnabled = _settings.LockdownModeEnabled,
                    currentUrl = _currentActiveUrl,
                    version = "1.0.0"
                };

                var response = await HttpClient.PostAsJsonAsync(endpoint, payload);
                if (response.IsSuccessStatusCode)
                {
                    var result = await response.Content.ReadFromJsonAsync<ServerResponse>();
                    if (result != null)
                    {
                        ProcessServerResponse(result);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CentralManagementService] Sync error: {ex.Message}");
            }
        }

        private void ProcessServerResponse(ServerResponse response)
        {
            // Process Remote Command
            if (response.command.HasValue && response.command.Value.ValueKind == JsonValueKind.Object)
            {
                if (response.command.Value.TryGetProperty("action", out var actionProp))
                {
                    string action = actionProp.GetString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(action))
                    {
                        RemoteCommandReceived?.Invoke(this, action);
                    }
                }
            }

            // Process Remote Config Push
            if (response.configUpdate.HasValue && response.configUpdate.Value.ValueKind == JsonValueKind.Object)
            {
                try
                {
                    var updateObj = response.configUpdate.Value;
                    bool updated = false;

                    if (updateObj.TryGetProperty("hotelName", out var hn) && !string.IsNullOrWhiteSpace(hn.GetString()))
                    {
                        _settings.HotelName = hn.GetString()!;
                        updated = true;
                    }

                    if (updateObj.TryGetProperty("homePageUrl", out var hp) && !string.IsNullOrWhiteSpace(hp.GetString()))
                    {
                        _settings.HomePageUrl = hp.GetString()!;
                        updated = true;
                    }

                    if (updateObj.TryGetProperty("lockdownModeEnabled", out var lm))
                    {
                        _settings.LockdownModeEnabled = lm.GetBoolean();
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

        public void Dispose()
        {
            _timer.Stop();
        }
    }
}
