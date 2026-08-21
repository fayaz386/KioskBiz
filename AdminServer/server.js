const http = require('http');
const fs = require('fs');
const path = require('path');
const url = require('url');

const PORT = 5050;

// In-memory store for connected kiosks & queued commands/configs
const kiosks = new Map(); // kioskId -> { info, lastSeen, queuedCommand, queuedConfig }

const server = http.createServer((req, res) => {
    const parsedUrl = url.parse(req.url, true);
    const pathname = parsedUrl.pathname;

    // Enable CORS
    res.setHeader('Access-Control-Allow-Origin', '*');
    res.setHeader('Access-Control-Allow-Methods', 'GET, POST, OPTIONS');
    res.setHeader('Access-Control-Allow-Headers', 'Content-Type');

    if (req.method === 'OPTIONS') {
        res.writeHead(204);
        res.end();
        return;
    }

    // API: Heartbeat from Kiosk App
    if (pathname === '/api/kiosk/heartbeat') {
        if (req.method === 'GET') {
            res.writeHead(200, { 'Content-Type': 'application/json' });
            res.end(JSON.stringify({ 
                status: 'online', 
                message: 'Heartbeat API endpoint is active. Kiosk applications send POST requests to this endpoint.' 
            }));
            return;
        }

        if (req.method === 'POST') {
            let body = '';
        req.on('data', chunk => { body += chunk.toString(); });
        req.on('end', () => {
            try {
                const payload = JSON.parse(body || '{}');
                const kioskId = payload.kioskId || payload.KioskId || 'unknown-kiosk';
                
                // Get remote IP address
                const clientIp = req.socket.remoteAddress?.replace(/^.*:/, '') || '127.0.0.1';

                let existing = kiosks.get(kioskId) || { queuedCommand: null, queuedConfig: null };

                const updatedInfo = {
                    kioskId: kioskId,
                    machineName: payload.machineName || payload.MachineName || 'Unknown PC',
                    hotelName: payload.hotelName || payload.HotelName || 'Default Hotel',
                    ipAddress: clientIp,
                    lockdownEnabled: payload.lockdownEnabled ?? payload.LockdownEnabled ?? false,
                    currentUrl: payload.currentUrl || payload.CurrentUrl || '',
                    version: payload.version || payload.Version || '1.0.0',
                    lastSeen: new Date().toISOString()
                };

                kiosks.set(kioskId, {
                    ...existing,
                    info: updatedInfo,
                    lastSeen: Date.now()
                });

                // Prepare response
                const responseData = {
                    success: true,
                    command: existing.queuedCommand ? { action: existing.queuedCommand } : null,
                    configUpdate: existing.queuedConfig || null
                };

                // Clear one-time queued command/config after consumption
                existing.queuedCommand = null;
                existing.queuedConfig = null;

                res.writeHead(200, { 'Content-Type': 'application/json' });
                res.end(JSON.stringify(responseData));
            } catch (err) {
                res.writeHead(400, { 'Content-Type': 'application/json' });
                res.end(JSON.stringify({ success: false, error: err.message }));
            }
        });
        return;
    }
}

    // API: Admin Dashboard - Get All Kiosks Status
    if (req.method === 'GET' && pathname === '/api/admin/kiosks') {
        const kioskList = [];
        const now = Date.now();

        for (const [id, data] of kiosks.entries()) {
            const isOnline = (now - data.lastSeen) < 30000; // heartbeat within 30s
            kioskList.push({
                ...data.info,
                isOnline
            });
        }

        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify(kioskList));
        return;
    }

    // API: Admin Dashboard - Send Remote Command
    if (req.method === 'POST' && pathname === '/api/admin/command') {
        let body = '';
        req.on('data', chunk => { body += chunk.toString(); });
        req.on('end', () => {
            try {
                const { kioskId, action } = JSON.parse(body || '{}');
                if (!kioskId || !action) {
                    res.writeHead(400, { 'Content-Type': 'application/json' });
                    res.end(JSON.stringify({ success: false, error: 'kioskId and action are required' }));
                    return;
                }

                if (kioskId === 'ALL') {
                    for (const [id, data] of kiosks.entries()) {
                        data.queuedCommand = action;
                    }
                } else {
                    const kiosk = kiosks.get(kioskId);
                    if (kiosk) {
                        kiosk.queuedCommand = action;
                    }
                }

                res.writeHead(200, { 'Content-Type': 'application/json' });
                res.end(JSON.stringify({ success: true, message: `Command '${action}' queued successfully` }));
            } catch (err) {
                res.writeHead(400, { 'Content-Type': 'application/json' });
                res.end(JSON.stringify({ success: false, error: err.message }));
            }
        });
        return;
    }

    // API: Admin Dashboard - Push Remote Config Update
    if (req.method === 'POST' && pathname === '/api/admin/config') {
        let body = '';
        req.on('data', chunk => { body += chunk.toString(); });
        req.on('end', () => {
            try {
                const { kioskId, configUpdate } = JSON.parse(body || '{}');
                if (!kioskId || !configUpdate) {
                    res.writeHead(400, { 'Content-Type': 'application/json' });
                    res.end(JSON.stringify({ success: false, error: 'kioskId and configUpdate are required' }));
                    return;
                }

                if (kioskId === 'ALL') {
                    for (const [id, data] of kiosks.entries()) {
                        data.queuedConfig = { ...data.queuedConfig, ...configUpdate };
                    }
                } else {
                    const kiosk = kiosks.get(kioskId);
                    if (kiosk) {
                        kiosk.queuedConfig = { ...kiosk.queuedConfig, ...configUpdate };
                    }
                }

                res.writeHead(200, { 'Content-Type': 'application/json' });
                res.end(JSON.stringify({ success: true, message: 'Config update queued successfully' }));
            } catch (err) {
                res.writeHead(400, { 'Content-Type': 'application/json' });
                res.end(JSON.stringify({ success: false, error: err.message }));
            }
        });
        return;
    }

    // Serve Admin Web Dashboard Page
    if (req.method === 'GET' && (pathname === '/' || pathname === '/index.html')) {
        const html = getDashboardHtml();
        res.writeHead(200, { 'Content-Type': 'text/html' });
        res.end(html);
        return;
    }

    res.writeHead(404, { 'Content-Type': 'text/plain' });
    res.end('404 Not Found');
});

function getDashboardHtml() {
    return `<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="UTF-8">
    <meta name="viewport" content="width=device-width, initial-scale=1.0">
    <title>KioskBiz - Admin Monitoring Portal</title>
    <link href="https://cdn.jsdelivr.net/npm/bootstrap@5.3.2/dist/css/bootstrap.min.css" rel="stylesheet">
    <link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/bootstrap-icons@1.11.1/font/bootstrap-icons.css">
    <style>
        body { background-color: #0f172a; color: #f8fafc; font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif; }
        .navbar { background-color: #1e293b; border-bottom: 1px solid #334155; }
        .card { background-color: #1e293b; border: 1px solid #334155; border-radius: 12px; color: #f8fafc; }
        .table { color: #f8fafc; }
        .table-dark { background-color: #1e293b; }
        .badge-online { background-color: #10b981; color: white; }
        .badge-offline { background-color: #ef4444; color: white; }
        .btn-action { margin-right: 4px; margin-bottom: 4px; }
        .stat-card { border-left: 4px solid #3b82f6; }
        .stat-card-online { border-left: 4px solid #10b981; }
    </style>
</head>
<body>
    <nav class="navbar navbar-expand-lg navbar-dark mb-4 py-3">
        <div class="container-fluid px-4">
            <a class="navbar-brand d-flex align-items-center gap-2 fw-bold fs-4" href="#">
                <i class="bi bi-display text-primary"></i> KioskBiz Admin Monitoring Portal
            </a>
            <span class="navbar-text text-light opacity-75">
                <i class="bi bi-broadcast text-success me-1"></i> Live Kiosk Telemetry Server
            </span>
        </div>
    </nav>

    <div class="container-fluid px-4">
        <!-- Stats Bar -->
        <div class="row g-3 mb-4">
            <div class="col-md-4">
                <div class="card p-3 stat-card">
                    <div class="text-secondary small fw-semibold text-uppercase">Total Connected Kiosks</div>
                    <div class="fs-2 fw-bold mt-1" id="totalKiosksCount">0</div>
                </div>
            </div>
            <div class="col-md-4">
                <div class="card p-3 stat-card-online">
                    <div class="text-secondary small fw-semibold text-uppercase">Active / Online Now</div>
                    <div class="fs-2 fw-bold mt-1 text-success" id="onlineKiosksCount">0</div>
                </div>
            </div>
            <div class="col-md-4">
                <div class="card p-3">
                    <div class="text-secondary small fw-semibold text-uppercase">Global Bulk Actions</div>
                    <div class="mt-2">
                        <button class="btn btn-sm btn-outline-warning" onclick="sendGlobalCommand('reset_session')">
                            <i class="bi bi-arrow-counterclockwise"></i> Reset All Sessions
                        </button>
                        <button class="btn btn-sm btn-outline-danger ms-1" onclick="sendGlobalCommand('restart_app')">
                            <i class="bi bi-power"></i> Restart All Apps
                        </button>
                    </div>
                </div>
            </div>
        </div>

        <!-- Main Kiosk List -->
        <div class="card shadow-sm mb-4">
            <div class="card-header bg-transparent border-secondary py-3 d-flex justify-content-between align-items-center">
                <h5 class="mb-0 fw-bold"><i class="bi bi-pc-display me-2 text-info"></i> Active Kiosk Monitors</h5>
                <button class="btn btn-sm btn-secondary" onclick="fetchKiosks()">
                    <i class="bi bi-arrow-repeat"></i> Refresh
                </button>
            </div>
            <div class="card-body p-0">
                <div class="table-responsive">
                    <table class="table table-hover align-middle mb-0">
                        <thead class="table-dark">
                            <tr>
                                <th>Status</th>
                                <th>Machine Name</th>
                                <th>Hotel Name</th>
                                <th>IP Address</th>
                                <th>Lockdown</th>
                                <th>Active Browser URL</th>
                                <th>Last Heartbeat</th>
                                <th>Remote Control</th>
                            </tr>
                        </thead>
                        <tbody id="kioskTableBody">
                            <tr>
                                <td colspan="8" class="text-center py-4 text-muted">
                                    <i class="bi bi-arrow-clockwise spinner-border spinner-border-sm me-2"></i> Listening for incoming kiosk heartbeats...
                                </td>
                            </tr>
                        </tbody>
                    </table>
                </div>
            </div>
        </div>

        <!-- Remote Configuration Modal -->
        <div class="modal fade" id="configModal" tabindex="-1">
            <div class="modal-dialog">
                <div class="modal-content bg-dark text-light border-secondary">
                    <div class="modal-header border-secondary">
                        <h5 class="modal-title"><i class="bi bi-sliders me-2"></i> Remote Kiosk Configuration</h5>
                        <button type="button" class="btn-close btn-close-white" data-bs-dismiss="modal"></button>
                    </div>
                    <div class="modal-body">
                        <input type="hidden" id="targetKioskId">
                        <div class="mb-3">
                            <label class="form-label">Hotel Name</label>
                            <input type="text" class="form-control bg-secondary text-white border-0" id="cfgHotelName">
                        </div>
                        <div class="mb-3">
                            <label class="form-label">Home Page URL</label>
                            <input type="url" class="form-control bg-secondary text-white border-0" id="cfgHomePageUrl">
                        </div>
                        <div class="form-check form-switch mb-3">
                            <input class="form-check-input" type="checkbox" id="cfgLockdown">
                            <label class="form-check-label">Enable Full Kiosk Lockdown Mode</label>
                        </div>
                    </div>
                    <div class="modal-footer border-secondary">
                        <button type="button" class="btn btn-secondary" data-bs-dismiss="modal">Cancel</button>
                        <button type="button" class="btn btn-primary" onclick="submitConfigUpdate()">Push Config Update</button>
                    </div>
                </div>
            </div>
        </div>
    </div>

    <script src="https://cdn.jsdelivr.net/npm/bootstrap@5.3.2/dist/js/bootstrap.bundle.min.js"></script>
    <script>
        let kioskCache = [];

        async function fetchKiosks() {
            try {
                const res = await fetch('/api/admin/kiosks');
                const data = await res.json();
                kioskCache = data;
                renderTable(data);
            } catch (e) {
                console.error('Error fetching kiosks:', e);
            }
        }

        function renderTable(kiosks) {
            const tbody = document.getElementById('kioskTableBody');
            document.getElementById('totalKiosksCount').innerText = kiosks.length;
            const onlineCount = kiosks.filter(k => k.isOnline).length;
            document.getElementById('onlineKiosksCount').innerText = onlineCount;

            if (kiosks.length === 0) {
                tbody.innerHTML = \`<tr>
                    <td colspan="8" class="text-center py-4 text-muted">
                        <i class="bi bi-info-circle me-1"></i> No kiosks registered yet. Launch KioskBiz on kiosk computers to begin monitoring.
                    </td>
                </tr>\`;
                return;
            }

            tbody.innerHTML = kiosks.map(k => {
                const statusBadge = k.isOnline 
                    ? '<span class="badge badge-online"><i class="bi bi-circle-fill fs-6 me-1"></i> Online</span>'
                    : '<span class="badge badge-offline"><i class="bi bi-slash-circle me-1"></i> Offline</span>';

                const lockdownBadge = k.lockdownEnabled
                    ? '<span class="badge bg-warning text-dark"><i class="bi bi-lock-fill"></i> Locked</span>'
                    : '<span class="badge bg-secondary"><i class="bi bi-unlock"></i> Unlocked</span>';

                const timeAgo = new Date(k.lastSeen).toLocaleTimeString();

                return \`<tr>
                    <td>\${statusBadge}</td>
                    <td class="fw-bold">\${escapeHtml(k.machineName)}</td>
                    <td>\${escapeHtml(k.hotelName)}</td>
                    <td><code>\${escapeHtml(k.ipAddress)}</code></td>
                    <td>\${lockdownBadge}</td>
                    <td style="max-width: 250px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;">
                        <a href="\${escapeHtml(k.currentUrl)}" target="_blank" class="text-info text-decoration-none">\${escapeHtml(k.currentUrl || 'N/A')}</a>
                    </td>
                    <td class="small text-muted">\${timeAgo}</td>
                    <td>
                        <button class="btn btn-sm btn-outline-info btn-action" onclick="openConfigModal('\${k.kioskId}')" title="Configure">
                            <i class="bi bi-gear-fill"></i>
                        </button>
                        <button class="btn btn-sm btn-outline-warning btn-action" onclick="sendCommand('\${k.kioskId}', 'reset_session')" title="Reset Session">
                            <i class="bi bi-arrow-counterclockwise"></i>
                        </button>
                        <button class="btn btn-sm btn-outline-danger btn-action" onclick="sendCommand('\${k.kioskId}', 'restart_app')" title="Restart Kiosk App">
                            <i class="bi bi-power"></i>
                        </button>
                        <button class="btn btn-sm btn-outline-danger btn-action" onclick="sendCommand('\${k.kioskId}', 'restart_pc')" title="Reboot Computer">
                            <i class="bi bi-pc"></i>
                        </button>
                    </td>
                </tr>\`;
            }).join('');
        }

        async function sendCommand(kioskId, action) {
            if (!confirm(\`Are you sure you want to send command '\${action}' to this kiosk?\`)) return;
            try {
                const res = await fetch('/api/admin/command', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ kioskId, action })
                });
                const result = await res.json();
                alert(result.message || 'Command sent');
            } catch (err) {
                alert('Error sending command: ' + err.message);
            }
        }

        async function sendGlobalCommand(action) {
            if (!confirm(\`Are you sure you want to send '\${action}' to ALL connected kiosks?\`)) return;
            sendCommand('ALL', action);
        }

        function openConfigModal(kioskId) {
            const kiosk = kioskCache.find(k => k.kioskId === kioskId);
            if (!kiosk) return;

            document.getElementById('targetKioskId').value = kioskId;
            document.getElementById('cfgHotelName').value = kiosk.hotelName || '';
            document.getElementById('cfgHomePageUrl').value = kiosk.currentUrl || 'https://www.google.com';
            document.getElementById('cfgLockdown').checked = !!kiosk.lockdownEnabled;

            const modal = new bootstrap.Modal(document.getElementById('configModal'));
            modal.show();
        }

        async function submitConfigUpdate() {
            const kioskId = document.getElementById('targetKioskId').value;
            const configUpdate = {
                hotelName: document.getElementById('cfgHotelName').value,
                homePageUrl: document.getElementById('cfgHomePageUrl').value,
                lockdownModeEnabled: document.getElementById('cfgLockdown').checked
            };

            try {
                const res = await fetch('/api/admin/config', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ kioskId, configUpdate })
                });
                const result = await res.json();
                alert(result.message || 'Config update queued');
                bootstrap.Modal.getInstance(document.getElementById('configModal')).hide();
            } catch (err) {
                alert('Error pushing config: ' + err.message);
            }
        }

        function escapeHtml(str) {
            return (str || '').toString().replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
        }

        // Auto refresh every 5 seconds
        fetchKiosks();
        setInterval(fetchKiosks, 5000);
    </script>
</body>
</html>`;
}

server.listen(PORT, () => {
    console.log(`====================================================`);
    console.log(` KioskBiz Admin Monitoring Portal is RUNNING!`);
    console.log(` Local Dashboard URL : http://localhost:${PORT}`);
    console.log(` Network Access URL  : http://<YOUR_IP_ADDRESS>:${PORT}`);
    console.log(` Kiosk Heartbeat API : http://localhost:${PORT}/api/kiosk/heartbeat`);
    console.log(`====================================================`);
});
