using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using KioskBiz.Models;

namespace KioskBiz.Services
{
    public class SelfUpdateResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public string? UpdaterScriptPath { get; set; }
    }

    public static class SelfUpdateService
    {
        private static readonly HttpClient DownloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

        public static async Task<SelfUpdateResult> DownloadAndStageUpdateAsync(
            AppSettings settings,
            string expectedSha256,
            Action<string>? onProgress = null)
        {
            string installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            string currentExe = Environment.ProcessPath ?? Path.Combine(installDir, "KioskBiz.exe");
            string workDir = Path.Combine(Path.GetTempPath(), $"KioskBizUpdate_{Guid.NewGuid():N}");
            string zipPath = Path.Combine(workDir, "update.zip");
            string extractDir = Path.Combine(workDir, "extracted");

            try
            {
                // 1. Pre-flight check: verify we can write to the KioskBiz folder BEFORE shutting down
                if (!CanWriteToDirectory(installDir, out string permError))
                {
                    return new SelfUpdateResult
                    {
                        Success = false,
                        Message = $"Cannot update '{installDir}': {permError}. Run KioskBiz once as Administrator (CORP) to grant KioskUser update permissions."
                    };
                }

                Directory.CreateDirectory(workDir);
                Directory.CreateDirectory(extractDir);

                // 2. Download update zip from Portal
                onProgress?.Invoke("Downloading update package from Portal...");
                string serverUrl = CentralManagementService.NormalizeServerUrl(settings.CentralServerUrl);
                if (string.IsNullOrWhiteSpace(serverUrl))
                {
                    return new SelfUpdateResult { Success = false, Message = "Portal Server URL is not configured." };
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, $"{serverUrl}/api/kiosk/update-package");
                req.Headers.Add("ngrok-skip-browser-warning", "true");
                if (!string.IsNullOrWhiteSpace(settings.CentralApiKey))
                {
                    req.Headers.Add("X-Kiosk-Key", settings.CentralApiKey.Trim());
                }

                using var res = await DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                if (!res.IsSuccessStatusCode)
                {
                    return new SelfUpdateResult
                    {
                        Success = false,
                        Message = $"Portal returned HTTP {(int)res.StatusCode} when downloading update package."
                    };
                }

                string serverSha = res.Headers.TryGetValues("X-Update-Sha256", out var vals)
                    ? (vals.FirstOrDefault() ?? string.Empty).Trim()
                    : string.Empty;

                using (var fs = File.Create(zipPath))
                {
                    await res.Content.CopyToAsync(fs);
                }

                // 3. Verify SHA-256 checksum
                onProgress?.Invoke("Verifying update package integrity...");
                string shaToMatch = !string.IsNullOrWhiteSpace(expectedSha256) ? expectedSha256.Trim() : serverSha;
                if (!string.IsNullOrWhiteSpace(shaToMatch))
                {
                    string actualSha = ComputeSha256Hex(zipPath);
                    if (!actualSha.Equals(shaToMatch, StringComparison.OrdinalIgnoreCase))
                    {
                        CleanupSafe(workDir);
                        return new SelfUpdateResult
                        {
                            Success = false,
                            Message = "Downloaded update package failed SHA-256 checksum verification."
                        };
                    }
                }

                // 4. Extract zip and locate root folder containing KioskBiz.exe + KioskBiz.dll
                onProgress?.Invoke("Extracting update files...");
                ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

                string? sourceRoot = FindKioskBizRoot(extractDir);
                if (string.IsNullOrWhiteSpace(sourceRoot))
                {
                    CleanupSafe(workDir);
                    return new SelfUpdateResult
                    {
                        Success = false,
                        Message = "Update zip is missing KioskBiz.exe or KioskBiz.dll. Zip the contents of the publish folder."
                    };
                }

                // 5. Generate hidden PowerShell swap-and-relaunch script
                onProgress?.Invoke("Installing update and restarting KioskBiz...");
                string scriptPath = Path.Combine(Path.GetTempPath(), $"KioskBizApplyUpdate_{Guid.NewGuid():N}.ps1");
                int pid = Process.GetCurrentProcess().Id;

                string psScript = BuildUpdaterPowerShellScript(
                    pid,
                    sourceRoot,
                    installDir,
                    currentExe,
                    workDir,
                    scriptPath,
                    serverUrl,
                    settings.CentralApiKey ?? string.Empty,
                    settings.KioskId ?? string.Empty,
                    string.IsNullOrWhiteSpace(settings.KioskDisplayName) ? Environment.MachineName : settings.KioskDisplayName);
                File.WriteAllText(scriptPath, psScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

                return new SelfUpdateResult
                {
                    Success = true,
                    Message = "Update downloaded and verified. Applying now...",
                    UpdaterScriptPath = scriptPath
                };
            }
            catch (Exception ex)
            {
                CleanupSafe(workDir);
                return new SelfUpdateResult
                {
                    Success = false,
                    Message = $"Update staging failed: {ex.Message}"
                };
            }
        }

        public static bool LaunchUpdaterScript(string scriptPath)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(psi);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool CanWriteToDirectory(string dir, out string error)
        {
            error = string.Empty;
            string probe = Path.Combine(dir, $".kioskbiz_write_test_{Guid.NewGuid():N}.tmp");
            try
            {
                // 1. Verify we can create & delete a file in the directory
                File.WriteAllText(probe, "ok");
                File.Delete(probe);

                // 2. Verify we can ALSO modify existing app files (not just create new ones under CREATOR OWNER!).
                // On Windows NTFS, standard users can sometimes create new files in C:\KioskBiz while being denied
                // overwrite permission on existing Admin-owned KioskBiz.dll / KioskBiz.deps.json.
                string[] existingProbes = new[]
                {
                    Path.Combine(dir, "KioskBiz.deps.json"),
                    Path.Combine(dir, "KioskBiz.runtimeconfig.json")
                };

                foreach (string existingFile in existingProbes)
                {
                    if (File.Exists(existingFile))
                    {
                        using var fs = new FileStream(existingFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                        break;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static string ComputeSha256Hex(string filePath)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            byte[] hash = sha.ComputeHash(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static string? FindKioskBizRoot(string extractDir)
        {
            if (File.Exists(Path.Combine(extractDir, "KioskBiz.exe")) &&
                File.Exists(Path.Combine(extractDir, "KioskBiz.dll")))
            {
                return extractDir;
            }

            foreach (string exeFile in Directory.GetFiles(extractDir, "KioskBiz.exe", SearchOption.AllDirectories))
            {
                string? dir = Path.GetDirectoryName(exeFile);
                if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "KioskBiz.dll")))
                {
                    return dir;
                }
            }
            return null;
        }

        private static string EscapePsSingleQuoted(string value)
        {
            return (value ?? string.Empty).Replace("'", "''");
        }

        private static string BuildUpdaterPowerShellScript(
            int targetPid,
            string sourceRoot,
            string targetDir,
            string relaunchExe,
            string tempWorkDir,
            string selfScriptPath,
            string portalServerUrl,
            string portalApiKey,
            string kioskId,
            string kioskName)
        {
            string sSrc = EscapePsSingleQuoted(sourceRoot);
            string sDst = EscapePsSingleQuoted(targetDir);
            string sExe = EscapePsSingleQuoted(relaunchExe);
            string sTmp = EscapePsSingleQuoted(tempWorkDir);
            string sSelf = EscapePsSingleQuoted(selfScriptPath);
            string sPortal = EscapePsSingleQuoted(portalServerUrl);
            string sKey = EscapePsSingleQuoted(portalApiKey);
            string sId = EscapePsSingleQuoted(kioskId);
            string sName = EscapePsSingleQuoted(kioskName);

            return $@"
$ErrorActionPreference = 'Continue'
$targetPid = {targetPid}
$src = '{sSrc}'
$dst = '{sDst}'
$exe = '{sExe}'
$tmp = '{sTmp}'
$self = '{sSelf}'
$portal = '{sPortal}'
$apiKey = '{sKey}'
$kioskId = '{sId}'
$kioskName = '{sName}'

# 1. Wait up to 10 seconds for KioskBiz to exit cleanly, then force stop any KioskBiz in this session
for ($i = 0; $i -lt 20; $i++) {{
    if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 500
}}
try {{
    $mySid = (Get-Process -Id $PID).SessionId
    Get-Process -Name 'KioskBiz' -ErrorAction SilentlyContinue | Where-Object {{ $_.SessionId -eq $mySid }} | Stop-Process -Force -ErrorAction SilentlyContinue
}} catch {{ }}
Start-Sleep -Milliseconds 800

# 2. Copy all files from update package into install directory (preserves kiosk_config.json & WebView2Data)
$failedFiles = @()
try {{
    $files = Get-ChildItem -Path $src -Recurse -File
    foreach ($f in $files) {{
        $rel = $f.FullName.Substring($src.Length).TrimStart('\', '/')
        if ($rel -ieq 'kiosk_config.json') {{ continue }}
        if ($rel -like 'KioskBiz.exe.WebView2\*') {{ continue }}

        $destPath = Join-Path $dst $rel
        $destParent = Split-Path -Parent $destPath
        if (-not (Test-Path $destParent)) {{
            New-Item -ItemType Directory -Path $destParent -Force | Out-Null
        }}

        $copied = $false
        $lastErr = ''
        for ($attempt = 0; $attempt -lt 8; $attempt++) {{
            try {{
                Copy-Item -Path $f.FullName -Destination $destPath -Force -ErrorAction Stop
                Unblock-File -Path $destPath -ErrorAction SilentlyContinue
                $copied = $true
                break
            }} catch {{
                $lastErr = $_.Exception.Message
                Start-Sleep -Milliseconds 500
            }}
        }}
        if (-not $copied) {{
            $failedFiles += ""$rel ($lastErr)""
        }}
    }}
}} catch {{
    $failedFiles += $_.Exception.Message
}}

# 2b. If critical files failed to overwrite (e.g., NTFS Access Denied), report exact error back to Portal
if ($failedFiles.Count -gt 0 -and -not [string]::IsNullOrWhiteSpace($portal)) {{
    try {{
        $errMsg = 'Could not overwrite: ' + (($failedFiles | Select-Object -First 3) -join '; ') + ' — Run icacls or launch once as Admin (CORP) to fix folder permissions.'
        $body = @{{
            kioskId = $kioskId
            kioskName = $kioskName
            status = 'failed'
            message = $errMsg
        }} | ConvertTo-Json -Compress
        $headers = @{{ 'ngrok-skip-browser-warning' = 'true' }}
        if (-not [string]::IsNullOrWhiteSpace($apiKey)) {{ $headers['X-Kiosk-Key'] = $apiKey }}
        Invoke-RestMethod -Uri ""$portal/api/kiosk/update-status"" -Method Post -ContentType 'application/json' -Headers $headers -Body $body -TimeoutSec 10 | Out-Null
    }} catch {{ }}
}}

# 3. Always relaunch KioskBiz so the kiosk never stays on a blank screen
try {{
    if (Test-Path $exe) {{
        Start-Process -FilePath $exe -WorkingDirectory $dst
    }}
}} catch {{ }}

# 4. Clean up temporary extracted files and this script
Start-Sleep -Seconds 2
try {{ Remove-Item -Path $tmp -Recurse -Force -ErrorAction SilentlyContinue }} catch {{ }}
try {{ Remove-Item -Path $self -Force -ErrorAction SilentlyContinue }} catch {{ }}
";
        }

        private static void CleanupSafe(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch { }
        }
    }
}
