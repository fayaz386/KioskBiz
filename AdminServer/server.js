const http = require('http');
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

const PORT = parseInt(process.env.PORT || '5050', 10);
const HOST = process.env.HOST || '0.0.0.0';
const DATA_DIR = path.join(__dirname, 'data');
const PUBLIC_DIR = path.join(__dirname, 'public');
const CONFIG_FILE = path.join(DATA_DIR, 'portal_config.json');
const KIOSKS_FILE = path.join(DATA_DIR, 'kiosks.json');
const EVENTS_FILE = path.join(DATA_DIR, 'events.json');
const USAGE_FILE = path.join(DATA_DIR, 'usage_history.json');
const SCREENS_DIR = path.join(DATA_DIR, 'screens');
const UPDATES_DIR = path.join(DATA_DIR, 'updates');
const UPDATE_ZIP_FILE = path.join(UPDATES_DIR, 'latest.zip');
const UPDATE_META_FILE = path.join(UPDATES_DIR, 'metadata.json');

const MAX_SCREEN_BYTES = 3 * 1024 * 1024; // 3 MB safety limit
const MAX_UPDATE_BYTES = 100 * 1024 * 1024; // 100 MB safety limit for update zip
const MAX_EVENTS = 250;
const MAX_USAGE_LOGS = 5000;
const SESSION_TTL_MS = 24 * 60 * 60 * 1000; // 24 hours

if (!fs.existsSync(DATA_DIR)) {
    fs.mkdirSync(DATA_DIR, { recursive: true });
}
if (!fs.existsSync(SCREENS_DIR)) {
    fs.mkdirSync(SCREENS_DIR, { recursive: true });
}
if (!fs.existsSync(UPDATES_DIR)) {
    fs.mkdirSync(UPDATES_DIR, { recursive: true });
}

function getUpdatePackageMeta() {
    try {
        if (fs.existsSync(UPDATE_ZIP_FILE) && fs.existsSync(UPDATE_META_FILE)) {
            const meta = JSON.parse(fs.readFileSync(UPDATE_META_FILE, 'utf8'));
            const stat = fs.statSync(UPDATE_ZIP_FILE);
            return {
                available: true,
                version: meta.version || 'unknown',
                fileName: meta.fileName || 'KioskBiz_Update.zip',
                notes: meta.notes || '',
                sha256: meta.sha256 || '',
                sizeBytes: stat.size,
                uploadedAt: meta.uploadedAt || stat.mtime.toISOString()
            };
        }
    } catch { }
    return { available: false };
}

function getOnlineThresholdMs(kioskInfo) {
    const mins = Math.max(1, parseInt(kioskInfo?.syncIntervalMinutes || portalConfig?.defaultSyncIntervalMinutes || 30, 10));
    // Legacy fallback: stay online for 2 full intervals + 2 minutes grace before marking Offline
    return (mins * 2 + 2) * 60 * 1000;
}

const SSE_DISCONNECT_GRACE_MS = 45000; // Allow 45s grace for quick ngrok/router SSE reconnects before marking Offline

function isKioskCurrentlyOnline(id, data, now = Date.now()) {
    const client = kioskSseClients.get(id);
    const sseConnected = !!(client && !client.writableEnded && !client.destroyed);
    if (sseConnected) return true;

    // For kiosks using the persistent SSE channel (v2.2+):
    // - If SSE dropped < 45s ago, keep online during reconnect
    // - If a fresh HTTP heartbeat arrived AFTER SSE dropped (within its check-in interval), the PC is still online
    // - Otherwise (app closed or PC powered off -> SSE dropped and no newer heartbeat), mark Offline within ~45s
    if (data.hasEverConnectedSse) {
        if (data.sseDisconnectedAt > 0 && (now - data.sseDisconnectedAt) < SSE_DISCONNECT_GRACE_MS) {
            return true;
        }
        if (data.lastSeenMs > (data.sseDisconnectedAt || 0) && (now - data.lastSeenMs) < getOnlineThresholdMs(data.info)) {
            return true;
        }
        return false;
    }

    return (now - data.lastSeenMs) < getOnlineThresholdMs(data.info);
}

function getSafeScreenFilePath(kioskId) {
    const safeId = String(kioskId || 'unknown').replace(/[^a-zA-Z0-9_-]/g, '_');
    return path.join(SCREENS_DIR, `${safeId}.jpg`);
}

// ---------- Password Hashing & Portal Config ----------

function hashPassword(password, salt = crypto.randomBytes(16).toString('hex')) {
    const derived = crypto.scryptSync(password, salt, 64).toString('hex');
    return `${salt}:${derived}`;
}

function verifyPassword(password, storedHash) {
    if (!storedHash || !storedHash.includes(':')) return false;
    const [salt, keyHex] = storedHash.split(':');
    const derived = crypto.scryptSync(password, salt, 64);
    const keyBuf = Buffer.from(keyHex, 'hex');
    if (derived.length !== keyBuf.length) return false;
    return crypto.timingSafeEqual(derived, keyBuf);
}

function loadPortalConfig() {
    let cfg = null;
    try {
        if (fs.existsSync(CONFIG_FILE)) {
            cfg = JSON.parse(fs.readFileSync(CONFIG_FILE, 'utf8'));
        }
    } catch (e) {
        console.error('Error loading portal_config.json:', e.message);
    }

    if (!cfg) {
        cfg = {
            adminUsername: process.env.ADMIN_USER || 'admin',
            adminPasswordHash: hashPassword(process.env.ADMIN_PASS || 'admin123'),
            kioskApiKey: process.env.KIOSK_API_KEY || 'kioskbiz-secret-2026',
            defaultSyncIntervalMinutes: parseInt(process.env.SYNC_INTERVAL_MINUTES || '30', 10) || 30,
            createdAt: new Date().toISOString()
        };
        savePortalConfig(cfg);
    } else {
        if (!cfg.defaultSyncIntervalMinutes) cfg.defaultSyncIntervalMinutes = 30;
        // Allow environment variables to override on live servers if explicitly supplied
        if (process.env.ADMIN_USER) cfg.adminUsername = process.env.ADMIN_USER;
        if (process.env.ADMIN_PASS) cfg.adminPasswordHash = hashPassword(process.env.ADMIN_PASS);
        if (process.env.KIOSK_API_KEY) cfg.kioskApiKey = process.env.KIOSK_API_KEY;
    }
    return cfg;
}

function savePortalConfig(cfg) {
    try {
        fs.writeFileSync(CONFIG_FILE, JSON.stringify(cfg, null, 2), 'utf8');
    } catch (e) {
        console.error('Error saving portal_config.json:', e.message);
    }
}

let portalConfig = loadPortalConfig();

// ---------- Persistent Kiosk Store & Event Log ----------

const kiosks = new Map(); // kioskId -> persisted metadata + runtime queues
const screenFrames = new Map(); // kioskId -> { buffer: Buffer, updatedAt: number, mode: string }
const kioskSseClients = new Map(); // kioskId -> ServerResponse (persistent SSE stream for instant Live View & commands)
const sessions = new Map(); // token -> { username, expiresAt }
let events = [];
let usageLogs = [];

function pushSseToKiosk(kioskId, eventName, payloadObj) {
    const client = kioskSseClients.get(kioskId);
    if (!client || client.writableEnded || client.destroyed) {
        if (client) kioskSseClients.delete(kioskId);
        return false;
    }
    try {
        client.write(`event: ${eventName}\ndata: ${JSON.stringify(payloadObj || {})}\n\n`);
        return true;
    } catch {
        kioskSseClients.delete(kioskId);
        return false;
    }
}

// Send lightweight SSE keepalive comments every 25s (does NOT count as new HTTP requests)
setInterval(() => {
    const now = Date.now();
    for (const [kioskId, client] of kioskSseClients.entries()) {
        if (client.writableEnded || client.destroyed) {
            kioskSseClients.delete(kioskId);
            const k = kiosks.get(kioskId);
            if (k && !k.sseDisconnectedAt) k.sseDisconnectedAt = now;
            continue;
        }
        try {
            client.write(': keepalive\n\n');
        } catch {
            kioskSseClients.delete(kioskId);
            const k = kiosks.get(kioskId);
            if (k) {
                k.hasEverConnectedSse = true;
                k.sseDisconnectedAt = now;
            }
        }
    }
}, 25000);

function loadPersistedData() {
    try {
        if (fs.existsSync(KIOSKS_FILE)) {
            const arr = JSON.parse(fs.readFileSync(KIOSKS_FILE, 'utf8'));
            if (Array.isArray(arr)) {
                for (const item of arr) {
                    if (item && item.kioskId) {
                        kiosks.set(item.kioskId, {
                            info: item,
                            lastSeenMs: item.lastSeen ? Date.parse(item.lastSeen) || 0 : 0,
                            wasOnline: false,
                            queuedCommand: null,
                            queuedConfig: null,
                            liveViewUntil: 0,
                            lastThumbAt: 0
                        });
                        // Restore last saved screen snapshot from disk if available
                        const screenFile = getSafeScreenFilePath(item.kioskId);
                        if (fs.existsSync(screenFile)) {
                            try {
                                const buf = fs.readFileSync(screenFile);
                                const stat = fs.statSync(screenFile);
                                screenFrames.set(item.kioskId, {
                                    buffer: buf,
                                    updatedAt: stat.mtimeMs,
                                    mode: 'interval',
                                    sizeBytes: buf.length
                                });
                            } catch { }
                        }
                    }
                }
            }
        }
    } catch (e) {
        console.error('Error loading kiosks.json:', e.message);
    }

    try {
        if (fs.existsSync(EVENTS_FILE)) {
            const arr = JSON.parse(fs.readFileSync(EVENTS_FILE, 'utf8'));
            if (Array.isArray(arr)) events = arr.slice(0, MAX_EVENTS);
        }
    } catch (e) {
        console.error('Error loading events.json:', e.message);
    }

    try {
        if (fs.existsSync(USAGE_FILE)) {
            const arr = JSON.parse(fs.readFileSync(USAGE_FILE, 'utf8'));
            if (Array.isArray(arr)) usageLogs = arr.slice(0, MAX_USAGE_LOGS);
        }
    } catch (e) {
        console.error('Error loading usage_history.json:', e.message);
    }
}

let saveUsageTimer = null;
function scheduleSaveUsageLogs() {
    if (saveUsageTimer) return;
    saveUsageTimer = setTimeout(() => {
        saveUsageTimer = null;
        try {
            fs.writeFileSync(USAGE_FILE, JSON.stringify(usageLogs, null, 2), 'utf8');
        } catch (e) {
            console.error('Error saving usage_history.json:', e.message);
        }
    }, 1000);
}

const VALID_USAGE_TYPES = new Set([
    'session_start',
    'session_end',
    'site_visit',
    'site_blocked',
    'download_blocked',
    'app_launch',
    'print'
]);

function recordKioskUsageBatch(kioskId, kioskName, hotelName, entries) {
    if (!Array.isArray(entries) || entries.length === 0) return 0;
    let added = 0;
    const normalized = [];

    for (const raw of entries) {
        if (!raw || typeof raw !== 'object') continue;
        const type = String(raw.type || '').trim().toLowerCase();
        if (!VALID_USAGE_TYPES.has(type)) continue;

        const parsedTime = Date.parse(raw.timestamp || '');
        const timestamp = Number.isFinite(parsedTime) ? new Date(parsedTime).toISOString() : new Date().toISOString();
        const domain = String(raw.domain || '').trim().slice(0, 120);
        const detail = String(raw.detail || '').trim().slice(0, 260);
        const durationSeconds = Math.max(0, Math.min(86400, parseInt(raw.durationSeconds || 0, 10) || 0));

        normalized.push({
            id: crypto.randomBytes(6).toString('hex'),
            timestamp,
            kioskId,
            kioskName: kioskName || 'Unknown Kiosk',
            hotelName: hotelName || '',
            type,
            domain,
            detail,
            durationSeconds
        });
        added++;
    }

    if (added > 0) {
        // Keep newest first
        normalized.sort((a, b) => Date.parse(b.timestamp) - Date.parse(a.timestamp));
        usageLogs = [...normalized, ...usageLogs]
            .sort((a, b) => Date.parse(b.timestamp) - Date.parse(a.timestamp))
            .slice(0, MAX_USAGE_LOGS);
        scheduleSaveUsageLogs();
    }
    return added;
}

function filterUsageLogs(queryParams) {
    const kioskId = String(queryParams.get('kioskId') || '').trim();
    const type = String(queryParams.get('type') || '').trim().toLowerCase();
    const days = parseInt(queryParams.get('days') || '0', 10) || 0;
    const q = String(queryParams.get('q') || '').trim().toLowerCase();
    const cutoffMs = days > 0 ? (Date.now() - days * 24 * 60 * 60 * 1000) : 0;

    return usageLogs.filter(entry => {
        if (kioskId && kioskId !== 'ALL' && entry.kioskId !== kioskId) return false;
        if (type && type !== 'all') {
            if (type === 'sessions' && entry.type !== 'session_start' && entry.type !== 'session_end') return false;
            else if (type === 'blocked' && entry.type !== 'site_blocked' && entry.type !== 'download_blocked') return false;
            else if (type !== 'sessions' && type !== 'blocked' && entry.type !== type) return false;
        }
        if (cutoffMs > 0 && Date.parse(entry.timestamp) < cutoffMs) return false;
        if (q) {
            const hay = `${entry.kioskName} ${entry.hotelName} ${entry.type} ${entry.domain} ${entry.detail}`.toLowerCase();
            if (!hay.includes(q)) return false;
        }
        return true;
    });
}

function buildUsageSummary(filteredLogs) {
    let totalSessions = 0;
    let totalSessionStarts = 0;
    let totalSessionDurationSec = 0;
    let totalSiteVisits = 0;
    let totalAppLaunches = 0;
    let totalPrints = 0;
    let totalBlocked = 0;

    const domainCounts = new Map();
    const appCounts = new Map();
    const kioskStats = new Map();

    for (const item of filteredLogs) {
        const kKey = item.kioskId || item.kioskName;
        if (!kioskStats.has(kKey)) {
            kioskStats.set(kKey, {
                kioskId: item.kioskId,
                kioskName: item.kioskName,
                sessions: 0,
                visits: 0,
                apps: 0,
                prints: 0,
                blocked: 0
            });
        }
        const ks = kioskStats.get(kKey);

        if (item.type === 'session_end') {
            totalSessions++;
            totalSessionDurationSec += (item.durationSeconds || 0);
            ks.sessions++;
        } else if (item.type === 'session_start') {
            totalSessionStarts++;
        } else if (item.type === 'site_visit') {
            totalSiteVisits++;
            ks.visits++;
            if (item.domain) {
                domainCounts.set(item.domain, (domainCounts.get(item.domain) || 0) + 1);
            }
        } else if (item.type === 'app_launch') {
            totalAppLaunches++;
            ks.apps++;
            if (item.detail) {
                appCounts.set(item.detail, (appCounts.get(item.detail) || 0) + 1);
            }
        } else if (item.type === 'print') {
            totalPrints++;
            ks.prints++;
        } else if (item.type === 'site_blocked' || item.type === 'download_blocked') {
            totalBlocked++;
            ks.blocked++;
        }
    }

    const effectiveSessions = Math.max(totalSessions, totalSessionStarts);
    const avgSessionSeconds = totalSessions > 0 ? Math.round(totalSessionDurationSec / totalSessions) : 0;

    const topDomains = Array.from(domainCounts.entries())
        .sort((a, b) => b[1] - a[1])
        .slice(0, 10)
        .map(([domain, count]) => ({ domain, count }));

    const topApps = Array.from(appCounts.entries())
        .sort((a, b) => b[1] - a[1])
        .slice(0, 10)
        .map(([name, count]) => ({ name, count }));

    const byKiosk = Array.from(kioskStats.values())
        .sort((a, b) => (b.sessions + b.visits + b.apps) - (a.sessions + a.visits + a.apps));

    return {
        totalEntries: filteredLogs.length,
        totalSessions: effectiveSessions,
        completedSessions: totalSessions,
        avgSessionSeconds,
        totalSiteVisits,
        totalAppLaunches,
        totalPrints,
        totalBlocked,
        topDomains,
        topApps,
        byKiosk
    };
}

function csvEscape(val) {
    const str = String(val ?? '');
    if (/[",\r\n]/.test(str)) {
        return '"' + str.replace(/"/g, '""') + '"';
    }
    return str;
}

let saveKiosksTimer = null;
function scheduleSaveKiosks() {
    if (saveKiosksTimer) return;
    saveKiosksTimer = setTimeout(() => {
        saveKiosksTimer = null;
        try {
            const list = Array.from(kiosks.values()).map(k => k.info);
            fs.writeFileSync(KIOSKS_FILE, JSON.stringify(list, null, 2), 'utf8');
        } catch (e) {
            console.error('Error saving kiosks.json:', e.message);
        }
    }, 1000);
}

function logEvent(type, kioskName, message) {
    const entry = {
        id: crypto.randomBytes(6).toString('hex'),
        timestamp: new Date().toISOString(),
        type, // 'online' | 'offline' | 'command' | 'config' | 'auth' | 'system'
        kioskName: kioskName || 'Portal',
        message
    };
    events.unshift(entry);
    if (events.length > MAX_EVENTS) events.length = MAX_EVENTS;
    try {
        fs.writeFileSync(EVENTS_FILE, JSON.stringify(events, null, 2), 'utf8');
    } catch { }
}

loadPersistedData();

// Background offline detector so Activity Log captures closed apps / powered-off PCs within ~25-35s
setInterval(() => {
    const now = Date.now();
    for (const [id, data] of kiosks.entries()) {
        const onlineNow = isKioskCurrentlyOnline(id, data, now);
        if (data.wasOnline && !onlineNow) {
            data.wasOnline = false;
            const label = data.info.customLabel || data.info.kioskName || data.info.machineName;
            const reason = data.hasEverConnectedSse
                ? 'Kiosk went offline (KioskBiz closed, computer turned off, or network disconnected).'
                : `Kiosk went offline (missed scheduled ${data.info.syncIntervalMinutes || 30}m check-in).`;
            logEvent('offline', label, reason);
        }
    }
    // Prune expired admin sessions
    for (const [token, sess] of sessions.entries()) {
        if (sess.expiresAt < now) sessions.delete(token);
    }
}, 10000);

// ---------- HTTP Helpers ----------

let liveWallUntil = 0;

function getClientIp(req) {
    const xff = req.headers['x-forwarded-for'];
    if (xff) {
        return String(xff).split(',')[0].trim();
    }
    const addr = req.socket.remoteAddress || '127.0.0.1';
    return addr.replace(/^::ffff:/, '');
}

function parseCookies(req) {
    const out = {};
    const header = req.headers.cookie || '';
    header.split(';').forEach(pair => {
        const idx = pair.indexOf('=');
        if (idx > 0) {
            const k = pair.slice(0, idx).trim();
            const v = pair.slice(idx + 1).trim();
            out[k] = decodeURIComponent(v);
        }
    });
    return out;
}

function getAuthenticatedAdmin(req) {
    const cookies = parseCookies(req);
    const token = cookies['kioskbiz_session'];
    if (!token) return null;
    const sess = sessions.get(token);
    if (!sess || sess.expiresAt < Date.now()) {
        if (sess) sessions.delete(token);
        return null;
    }
    return sess;
}

function isKioskAuthorized(req) {
    const expected = (portalConfig.kioskApiKey || '').trim();
    if (!expected) return true;
    const provided = String(req.headers['x-kiosk-key'] || '').trim();
    if (provided.length !== expected.length) return false;
    return crypto.timingSafeEqual(Buffer.from(provided), Buffer.from(expected));
}

function sendJson(res, statusCode, obj) {
    res.writeHead(statusCode, {
        'Content-Type': 'application/json; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(JSON.stringify(obj));
}

function readJsonBody(req, maxBytes = 1024 * 1024) {
    return new Promise((resolve, reject) => {
        let size = 0;
        const chunks = [];
        req.on('data', chunk => {
            size += chunk.length;
            if (size > maxBytes) {
                reject(new Error('Payload too large'));
                req.destroy();
                return;
            }
            chunks.push(chunk);
        });
        req.on('end', () => {
            try {
                const raw = Buffer.concat(chunks).toString('utf8');
                resolve(raw ? JSON.parse(raw) : {});
            } catch (e) {
                reject(new Error('Invalid JSON payload'));
            }
        });
        req.on('error', reject);
    });
}

function readRawBody(req, maxBytes = MAX_SCREEN_BYTES) {
    return new Promise((resolve, reject) => {
        let size = 0;
        const chunks = [];
        req.on('data', chunk => {
            size += chunk.length;
            if (size > maxBytes) {
                reject(new Error('Image payload too large'));
                req.destroy();
                return;
            }
            chunks.push(chunk);
        });
        req.on('end', () => resolve(Buffer.concat(chunks)));
        req.on('error', reject);
    });
}

function serveStaticFile(res, filePath) {
    const ext = path.extname(filePath).toLowerCase();
    const mimeTypes = {
        '.html': 'text/html; charset=utf-8',
        '.css': 'text/css; charset=utf-8',
        '.js': 'application/javascript; charset=utf-8',
        '.json': 'application/json; charset=utf-8',
        '.svg': 'image/svg+xml',
        '.png': 'image/png',
        '.ico': 'image/x-icon'
    };

    fs.readFile(filePath, (err, content) => {
        if (err) {
            res.writeHead(404, { 'Content-Type': 'text/plain' });
            res.end('404 Not Found');
            return;
        }
        res.writeHead(200, {
            'Content-Type': mimeTypes[ext] || 'application/octet-stream',
            'Cache-Control': 'no-cache'
        });
        res.end(content);
    });
}

// ---------- HTTP Server ----------

const server = http.createServer(async (req, res) => {
    const parsedUrl = new URL(req.url || '/', `http://${req.headers.host || 'localhost'}`);
    const pathname = parsedUrl.pathname || '/';
    const query = parsedUrl.searchParams;

    res.setHeader('Access-Control-Allow-Origin', '*');
    res.setHeader('Access-Control-Allow-Methods', 'GET, POST, PATCH, DELETE, OPTIONS');
    res.setHeader('Access-Control-Allow-Headers', 'Content-Type, X-Kiosk-Key, X-Update-Version, X-File-Name, X-Update-Notes');

    if (req.method === 'OPTIONS') {
        res.writeHead(204);
        res.end();
        return;
    }

    // ---------- Public Health Check ----------
    if (req.method === 'GET' && pathname === '/health') {
        const now = Date.now();
        let online = 0;
        for (const [id, d] of kiosks.entries()) {
            if (isKioskCurrentlyOnline(id, d, now)) online++;
        }
        return sendJson(res, 200, { status: 'ok', totalKiosks: kiosks.size, onlineKiosks: online, serverTime: new Date().toISOString() });
    }

    // ---------- Kiosk Endpoints (Protected by X-Kiosk-Key) ----------

    if (req.method === 'GET' && pathname === '/api/kiosk/ping') {
        if (!isKioskAuthorized(req)) {
            return sendJson(res, 401, { success: false, error: 'Invalid Portal Connection Key' });
        }
        return sendJson(res, 200, { success: true, status: 'online', serverTime: new Date().toISOString(), version: '2.2.0' });
    }

    // Persistent SSE Push Channel (1 single HTTP connection per kiosk for instant Live View & commands!)
    if (req.method === 'GET' && pathname === '/api/kiosk/events') {
        if (!isKioskAuthorized(req)) {
            return sendJson(res, 401, { success: false, error: 'Unauthorized kiosk key' });
        }
        const kioskId = String(query.get('kioskId') || '').trim();
        if (!kioskId) {
            return sendJson(res, 400, { success: false, error: 'kioskId is required' });
        }

        // Replace any stale SSE connection for this kiosk
        const prev = kioskSseClients.get(kioskId);
        if (prev && !prev.writableEnded) {
            try { prev.end(); } catch { }
        }

        // Enable TCP keepalive so sudden power loss / network unplug is detected quickly
        if (req.socket && typeof req.socket.setKeepAlive === 'function') {
            req.socket.setKeepAlive(true, 15000);
        }

        res.writeHead(200, {
            'Content-Type': 'text/event-stream; charset=utf-8',
            'Cache-Control': 'no-cache, no-transform',
            'Connection': 'keep-alive',
            'X-Accel-Buffering': 'no'
        });
        res.write(`event: connected\ndata: ${JSON.stringify({ kioskId, serverTime: new Date().toISOString() })}\n\n`);
        kioskSseClients.set(kioskId, res);

        // Flush any already-queued command/config immediately upon connect
        const existing = kiosks.get(kioskId);
        if (existing) {
            const wasOffline = !existing.wasOnline;
            existing.lastSeenMs = Date.now();
            existing.wasOnline = true;
            existing.hasEverConnectedSse = true;
            existing.sseDisconnectedAt = 0;
            if (wasOffline) {
                const label = existing.info.customLabel || existing.info.kioskName || existing.info.machineName;
                logEvent('online', label, `Kiosk reconnected live (${getClientIp(req)}).`);
            }
            if (existing.queuedCommand) {
                if (pushSseToKiosk(kioskId, 'command', existing.queuedCommand)) {
                    existing.queuedCommand = null;
                }
            }
            if (existing.queuedConfig) {
                if (pushSseToKiosk(kioskId, 'config', existing.queuedConfig)) {
                    existing.queuedConfig = null;
                }
            }
        }

        req.on('close', () => {
            if (kioskSseClients.get(kioskId) === res) {
                kioskSseClients.delete(kioskId);
                const k = kiosks.get(kioskId);
                if (k) {
                    k.hasEverConnectedSse = true;
                    k.sseDisconnectedAt = Date.now();
                }
            }
        });
        return;
    }

    if (pathname === '/api/kiosk/heartbeat') {
        if (req.method === 'GET') {
            return sendJson(res, 200, { status: 'online', message: 'KioskBiz Heartbeat API active. POST heartbeats here.' });
        }

        if (req.method === 'POST') {
            if (!isKioskAuthorized(req)) {
                return sendJson(res, 401, { success: false, error: 'Unauthorized kiosk key' });
            }

            try {
                const payload = await readJsonBody(req, MAX_SCREEN_BYTES + 256 * 1024);
                const kioskId = String(payload.kioskId || payload.KioskId || '').trim();
                if (!kioskId) {
                    return sendJson(res, 400, { success: false, error: 'kioskId is required' });
                }

                const now = Date.now();
                const remoteIp = getClientIp(req);
                let existing = kiosks.get(kioskId);
                const isNew = !existing;

                if (!existing) {
                    existing = {
                        info: {},
                        lastSeenMs: 0,
                        wasOnline: false,
                        queuedCommand: null,
                        queuedConfig: null,
                        liveViewUntil: 0,
                        lastThumbAt: 0
                    };
                }

                const displayName = existing.info.customLabel || payload.kioskName || payload.machineName || payload.MachineName || 'Unknown PC';
                const syncIntervalMinutes = Math.max(1, Math.min(1440, parseInt(payload.syncIntervalMinutes || existing.info.syncIntervalMinutes || portalConfig.defaultSyncIntervalMinutes || 30, 10)));

                existing.info = {
                    ...existing.info,
                    kioskId,
                    kioskName: payload.kioskName || payload.machineName || existing.info.kioskName || 'Unknown PC',
                    customLabel: existing.info.customLabel || '',
                    locationNote: existing.info.locationNote || '',
                    machineName: payload.machineName || payload.MachineName || existing.info.machineName || 'Unknown PC',
                    hotelName: payload.hotelName || payload.HotelName || existing.info.hotelName || 'Hotel Business Centre',
                    logoImagePath: typeof payload.logoImagePath === 'string' ? payload.logoImagePath : (existing.info.logoImagePath || 'Assets/hotel_logo.png'),
                    loggedInUser: payload.loggedInUser || existing.info.loggedInUser || '',
                    isAdminSession: payload.isAdminSession ?? existing.info.isAdminSession ?? false,
                    localIp: payload.localIp || existing.info.localIp || '',
                    ipAddress: remoteIp,
                    lockdownEnabled: payload.lockdownEnabled ?? payload.LockdownEnabled ?? false,
                    blockBrowserDownloads: payload.blockBrowserDownloads ?? existing.info.blockBrowserDownloads ?? true,
                    blockDriveAccess: payload.blockDriveAccess ?? existing.info.blockDriveAccess ?? true,
                    blockUsbStorage: payload.blockUsbStorage ?? existing.info.blockUsbStorage ?? false,
                    autoResetDownloads: payload.autoResetDownloads ?? existing.info.autoResetDownloads ?? true,
                    maintenanceModeEnabled: payload.maintenanceModeEnabled ?? existing.info.maintenanceModeEnabled ?? false,
                    maintenanceMessage: typeof payload.maintenanceMessage === 'string' && payload.maintenanceMessage.trim()
                        ? payload.maintenanceMessage.trim()
                        : (existing.info.maintenanceMessage || 'Maintenance Mode. Not currently available. Sorry for Inconvenience.'),
                    designatedPrinterName: typeof payload.designatedPrinterName === 'string' ? payload.designatedPrinterName : (existing.info.designatedPrinterName || ''),
                    showPrintDialog: payload.showPrintDialog ?? existing.info.showPrintDialog ?? true,
                    installedPrinters: Array.isArray(payload.installedPrinters) ? payload.installedPrinters : (existing.info.installedPrinters || []),
                    filterEnabled: payload.filterEnabled ?? existing.info.filterEnabled ?? true,
                    blockAdultContent: payload.blockAdultContent ?? existing.info.blockAdultContent ?? true,
                    blockedDomains: Array.isArray(payload.blockedDomains) ? payload.blockedDomains : (existing.info.blockedDomains || []),
                    blockedKeywords: Array.isArray(payload.blockedKeywords) ? payload.blockedKeywords : (existing.info.blockedKeywords || []),
                    allowedApps: Array.isArray(payload.allowedApps) ? payload.allowedApps : (existing.info.allowedApps || []),
                    screenSaverActive: payload.screenSaverActive ?? false,
                    allowRemoteLiveView: payload.allowRemoteLiveView ?? true,
                    syncIntervalMinutes,
                    activeTab: payload.activeTab || 'Web Browser',
                    currentUrl: payload.currentUrl || payload.CurrentUrl || '',
                    homePageUrl: payload.homePageUrl || existing.info.homePageUrl || 'https://www.google.ca',
                    idleTimeoutSeconds: payload.idleTimeoutSeconds || existing.info.idleTimeoutSeconds || 240,
                    enableScreenSaver: payload.enableScreenSaver ?? existing.info.enableScreenSaver ?? true,
                    uptimeMinutes: payload.uptimeMinutes ?? 0,
                    memoryUsageMb: payload.memoryUsageMb ?? 0,
                    version: payload.version || payload.Version || '2.1.0',
                    lastSeen: new Date(now).toISOString()
                };

                // If kiosk just checked in on the uploaded update package version, mark its update status completed!
                const activePkg = getUpdatePackageMeta();
                if (activePkg.available &&
                    existing.info.version === activePkg.version &&
                    ['sent', 'queued', 'downloading', 'installing', 'waiting_guest'].includes(existing.info.lastUpdateStatus || '')) {
                    existing.info.lastUpdateStatus = 'completed';
                    existing.info.lastUpdateMessage = `✓ Updated to v${activePkg.version} successfully.`;
                    existing.info.lastUpdateAt = new Date(now).toISOString();
                }

                // Ingest any batched usage logs piggybacked on the heartbeat (0 extra HTTP requests!)
                if (Array.isArray(payload.usageLogs) && payload.usageLogs.length > 0) {
                    recordKioskUsageBatch(kioskId, displayName, existing.info.hotelName, payload.usageLogs);
                }

                // Save embedded JPEG screenshot directly from the single heartbeat request
                if (typeof payload.screenshotBase64 === 'string' && payload.screenshotBase64.length > 100) {
                    try {
                        const imgBuf = Buffer.from(payload.screenshotBase64, 'base64');
                        if (imgBuf.length > 100 && imgBuf.length <= MAX_SCREEN_BYTES) {
                            screenFrames.set(kioskId, {
                                buffer: imgBuf,
                                updatedAt: now,
                                mode: 'interval',
                                sizeBytes: imgBuf.length
                            });
                            fs.writeFile(getSafeScreenFilePath(kioskId), imgBuf, () => { });
                        }
                    } catch { }
                }

                if (isNew) {
                    logEvent('online', displayName, `New kiosk registered from ${remoteIp} (${existing.info.machineName}, interval ${syncIntervalMinutes}m).`);
                } else if (!existing.wasOnline) {
                    logEvent('online', displayName, `Kiosk checked in online (${remoteIp}).`);
                }

                existing.lastSeenMs = now;
                existing.wasOnline = true;
                kiosks.set(kioskId, existing);
                scheduleSaveKiosks();

                const liveViewRequested = (now < existing.liveViewUntil || now < liveWallUntil);

                const responseData = {
                    success: true,
                    command: existing.queuedCommand || null,
                    configUpdate: existing.queuedConfig || null,
                    liveViewRequested,
                    thumbnailRequested: false
                };

                existing.queuedCommand = null;
                existing.queuedConfig = null;

                return sendJson(res, 200, responseData);
            } catch (err) {
                return sendJson(res, 400, { success: false, error: err.message });
            }
        }
    }

    // Kiosk Batched Usage Log Upload (flushed on session end or on-demand from portal)
    if (req.method === 'POST' && pathname === '/api/kiosk/usage') {
        if (!isKioskAuthorized(req)) {
            return sendJson(res, 401, { success: false, error: 'Unauthorized kiosk key' });
        }
        try {
            const body = await readJsonBody(req, 1024 * 1024);
            const kioskId = String(body.kioskId || '').trim();
            if (!kioskId) {
                return sendJson(res, 400, { success: false, error: 'kioskId is required' });
            }
            const k = kiosks.get(kioskId);
            const label = k?.info?.customLabel || body.kioskName || k?.info?.kioskName || k?.info?.machineName || 'Unknown Kiosk';
            const hotel = body.hotelName || k?.info?.hotelName || '';
            const count = recordKioskUsageBatch(kioskId, label, hotel, body.logs || []);
            return sendJson(res, 200, { success: true, recorded: count });
        } catch (err) {
            return sendJson(res, 400, { success: false, error: err.message });
        }
    }

    // Kiosk Update Package Download (streams latest.zip to authenticated kiosk)
    if (req.method === 'GET' && pathname === '/api/kiosk/update-package') {
        if (!isKioskAuthorized(req)) {
            return sendJson(res, 401, { success: false, error: 'Unauthorized kiosk key' });
        }
        const meta = getUpdatePackageMeta();
        if (!meta.available || !fs.existsSync(UPDATE_ZIP_FILE)) {
            return sendJson(res, 404, { success: false, error: 'No update package uploaded on portal' });
        }
        res.writeHead(200, {
            'Content-Type': 'application/zip',
            'Content-Length': meta.sizeBytes,
            'Content-Disposition': `attachment; filename="${meta.fileName.replace(/"/g, '')}"`,
            'X-Update-Version': meta.version,
            'X-Update-Sha256': meta.sha256,
            'Cache-Control': 'no-store'
        });
        fs.createReadStream(UPDATE_ZIP_FILE).pipe(res);
        return;
    }

    // Kiosk Self-Update Progress / Error Callback
    if (req.method === 'POST' && pathname === '/api/kiosk/update-status') {
        if (!isKioskAuthorized(req)) {
            return sendJson(res, 401, { success: false, error: 'Unauthorized kiosk key' });
        }
        try {
            const body = await readJsonBody(req);
            const kioskId = String(body.kioskId || '').trim();
            const status = String(body.status || '').trim();
            const message = String(body.message || '').trim();
            const k = kiosks.get(kioskId);
            const label = k?.info?.customLabel || body.kioskName || k?.info?.kioskName || k?.info?.machineName || 'Unknown Kiosk';
            if (k) {
                k.info.lastUpdateStatus = status;
                k.info.lastUpdateMessage = message;
                k.info.lastUpdateAt = new Date().toISOString();
                scheduleSaveKiosks();
            }
            logEvent('system', label, `App Update [${status.toUpperCase()}]: ${message}`);
            return sendJson(res, 200, { success: true });
        } catch (err) {
            return sendJson(res, 400, { success: false, error: err.message });
        }
    }

    // Kiosk Screen Upload (JPEG binary body)
    if (req.method === 'POST' && pathname === '/api/kiosk/screen') {
        if (!isKioskAuthorized(req)) {
            return sendJson(res, 401, { success: false, error: 'Unauthorized kiosk key' });
        }

        const kioskId = String(query.get('kioskId') || '').trim();
        const mode = String(query.get('mode') || 'live');
        if (!kioskId) {
            return sendJson(res, 400, { success: false, error: 'kioskId query parameter is required' });
        }

        try {
            const buffer = await readRawBody(req, MAX_SCREEN_BYTES);
            if (!buffer || buffer.length < 100) {
                return sendJson(res, 400, { success: false, error: 'Empty or invalid image frame' });
            }

            const now = Date.now();
            screenFrames.set(kioskId, {
                buffer,
                updatedAt: now,
                mode,
                sizeBytes: buffer.length
            });
            fs.writeFile(getSafeScreenFilePath(kioskId), buffer, () => { });

            const k = kiosks.get(kioskId);
            if (k) {
                k.lastSeenMs = now;
                k.info.lastSeen = new Date(now).toISOString();
                const stillNeeded = (now < k.liveViewUntil || now < liveWallUntil);
                if (mode === 'live' && !stillNeeded) {
                    // Signal kiosk to stop 1-FPS streaming until an admin requests Live View again
                    res.writeHead(204);
                    res.end();
                    return;
                }
            }

            return sendJson(res, 200, { success: true, bytes: buffer.length });
        } catch (err) {
            return sendJson(res, 400, { success: false, error: err.message });
        }
    }

    // ---------- Admin Authentication Endpoints ----------

    if (req.method === 'GET' && pathname === '/api/auth/me') {
        const sess = getAuthenticatedAdmin(req);
        if (!sess) {
            return sendJson(res, 200, { authenticated: false });
        }
        return sendJson(res, 200, { authenticated: true, username: sess.username });
    }

    if (req.method === 'POST' && pathname === '/api/auth/login') {
        try {
            const { username, password } = await readJsonBody(req);
            if (
                String(username || '').trim().toLowerCase() === portalConfig.adminUsername.toLowerCase() &&
                verifyPassword(String(password || ''), portalConfig.adminPasswordHash)
            ) {
                const token = crypto.randomBytes(32).toString('hex');
                sessions.set(token, {
                    username: portalConfig.adminUsername,
                    expiresAt: Date.now() + SESSION_TTL_MS
                });
                logEvent('auth', 'Portal', `Admin '${portalConfig.adminUsername}' signed in from ${getClientIp(req)}.`);
                res.writeHead(200, {
                    'Content-Type': 'application/json; charset=utf-8',
                    'Set-Cookie': `kioskbiz_session=${token}; HttpOnly; Path=/; SameSite=Lax; Max-Age=${Math.floor(SESSION_TTL_MS / 1000)}`
                });
                res.end(JSON.stringify({ success: true, username: portalConfig.adminUsername }));
                return;
            }
            return sendJson(res, 401, { success: false, error: 'Invalid username or password.' });
        } catch (err) {
            return sendJson(res, 400, { success: false, error: err.message });
        }
    }

    if (req.method === 'POST' && pathname === '/api/auth/logout') {
        const cookies = parseCookies(req);
        if (cookies['kioskbiz_session']) {
            sessions.delete(cookies['kioskbiz_session']);
        }
        res.writeHead(200, {
            'Content-Type': 'application/json; charset=utf-8',
            'Set-Cookie': 'kioskbiz_session=; HttpOnly; Path=/; SameSite=Lax; Max-Age=0'
        });
        res.end(JSON.stringify({ success: true }));
        return;
    }

    // ---------- Admin Protected API Routes ----------

    if (pathname.startsWith('/api/admin/')) {
        const sess = getAuthenticatedAdmin(req);
        if (!sess) {
            return sendJson(res, 401, { success: false, error: 'Authentication required' });
        }

        // GET /api/admin/kiosks
        if (req.method === 'GET' && pathname === '/api/admin/kiosks') {
            const now = Date.now();
            const list = [];
            for (const [id, data] of kiosks.entries()) {
                const sseConnected = kioskSseClients.has(id) && !kioskSseClients.get(id).writableEnded;
                const isOnline = isKioskCurrentlyOnline(id, data, now);
                const frame = screenFrames.get(id);
                const intervalMins = data.info.syncIntervalMinutes || portalConfig.defaultSyncIntervalMinutes || 30;
                list.push({
                    ...data.info,
                    syncIntervalMinutes: intervalMins,
                    displayName: data.info.customLabel || data.info.kioskName || data.info.machineName,
                    isOnline,
                    instantLiveReady: sseConnected,
                    hasScreenFrame: !!frame,
                    lastFrameAt: frame ? new Date(frame.updatedAt).toISOString() : null,
                    lastFrameAgeSec: frame ? Math.max(0, Math.round((now - frame.updatedAt) / 1000)) : null,
                    lastFrameSizeKb: frame ? Math.round(frame.sizeBytes / 1024) : null,
                    liveViewActive: now < data.liveViewUntil || now < liveWallUntil
                });
            }
            // Sort online first, then alphabetically by display name
            list.sort((a, b) => {
                if (a.isOnline !== b.isOnline) return a.isOnline ? -1 : 1;
                return (a.displayName || '').localeCompare(b.displayName || '');
            });
            return sendJson(res, 200, list);
        }

        // GET /api/admin/kiosks/:id/screen
        const screenMatch = pathname.match(/^\/api\/admin\/kiosks\/([^/]+)\/screen$/);
        if (req.method === 'GET' && screenMatch) {
            const kioskId = decodeURIComponent(screenMatch[1]);
            const isLiveRequest = query.get('live') === '1' || query.get('live') === 'true';
            const k = kiosks.get(kioskId);

            if (k && isLiveRequest) {
                k.liveViewUntil = Date.now() + 15000;
            }

            const frame = screenFrames.get(kioskId);
            if (!frame || !frame.buffer) {
                res.writeHead(404, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
                res.end(JSON.stringify({ success: false, error: 'No screen frame received yet' }));
                return;
            }

            res.writeHead(200, {
                'Content-Type': 'image/jpeg',
                'Content-Length': frame.buffer.length,
                'Cache-Control': 'no-store, no-cache, must-revalidate',
                'X-Frame-Updated-At': String(frame.updatedAt),
                'X-Frame-Mode': frame.mode || 'live'
            });
            res.end(frame.buffer);
            return;
        }

        // POST /api/admin/kiosks/:id/capture-now (instantly triggers a live screen capture on demand via SSE!)
        const captureNowMatch = pathname.match(/^\/api\/admin\/kiosks\/([^/]+)\/capture-now$/);
        if (req.method === 'POST' && captureNowMatch) {
            const targetId = decodeURIComponent(captureNowMatch[1]);
            const now = Date.now();
            if (targetId === 'ALL') {
                let pushedCount = 0;
                for (const [id, k] of kiosks.entries()) {
                    if (pushSseToKiosk(id, 'capture_now', { requestedAt: now, mode: 'live' })) {
                        pushedCount++;
                    }
                }
                return sendJson(res, 200, { success: true, instant: pushedCount > 0, pushedCount, requestedAt: now });
            } else {
                const k = kiosks.get(targetId);
                if (!k) return sendJson(res, 404, { success: false, error: 'Kiosk not found' });
                const pushed = pushSseToKiosk(targetId, 'capture_now', { requestedAt: now, mode: 'live' });
                return sendJson(res, 200, { success: true, instant: pushed, requestedAt: now });
            }
        }

        // POST /api/admin/live-ping (keeps Live View or Live Wall streaming)
        if (req.method === 'POST' && pathname === '/api/admin/live-ping') {
            try {
                const { kioskId } = await readJsonBody(req);
                const now = Date.now();
                if (kioskId === 'ALL') {
                    liveWallUntil = now + 15000;
                    for (const [id] of kiosks.entries()) {
                        pushSseToKiosk(id, 'capture_now', { requestedAt: now, mode: 'live' });
                    }
                } else if (kioskId && kiosks.has(kioskId)) {
                    kiosks.get(kioskId).liveViewUntil = now + 15000;
                    pushSseToKiosk(kioskId, 'capture_now', { requestedAt: now, mode: 'live' });
                }
                return sendJson(res, 200, { success: true });
            } catch (err) {
                return sendJson(res, 400, { success: false, error: err.message });
            }
        }

        // PATCH /api/admin/kiosks/:id (rename / set location note)
        const kioskItemMatch = pathname.match(/^\/api\/admin\/kiosks\/([^/]+)$/);
        if (req.method === 'PATCH' && kioskItemMatch) {
            const kioskId = decodeURIComponent(kioskItemMatch[1]);
            const k = kiosks.get(kioskId);
            if (!k) return sendJson(res, 404, { success: false, error: 'Kiosk not found' });

            try {
                const body = await readJsonBody(req);
                if (typeof body.customLabel === 'string') k.info.customLabel = body.customLabel.trim();
                if (typeof body.locationNote === 'string') k.info.locationNote = body.locationNote.trim();
                scheduleSaveKiosks();
                logEvent('config', k.info.customLabel || k.info.machineName, 'Updated kiosk label/location in portal.');
                return sendJson(res, 200, { success: true });
            } catch (err) {
                return sendJson(res, 400, { success: false, error: err.message });
            }
        }

        // DELETE /api/admin/kiosks/:id (remove old/decommissioned kiosk)
        if (req.method === 'DELETE' && kioskItemMatch) {
            const kioskId = decodeURIComponent(kioskItemMatch[1]);
            const k = kiosks.get(kioskId);
            if (!k) return sendJson(res, 404, { success: false, error: 'Kiosk not found' });
            const name = k.info.customLabel || k.info.kioskName || k.info.machineName;
            kiosks.delete(kioskId);
            screenFrames.delete(kioskId);
            try { fs.rmSync(getSafeScreenFilePath(kioskId), { force: true }); } catch { }
            scheduleSaveKiosks();
            logEvent('system', name, 'Removed kiosk from portal registry.');
            return sendJson(res, 200, { success: true });
        }

        // POST /api/admin/command
        if (req.method === 'POST' && pathname === '/api/admin/command') {
            try {
                const { kioskId, action, value } = await readJsonBody(req);
                if (!kioskId || !action) {
                    return sendJson(res, 400, { success: false, error: 'kioskId and action are required' });
                }

                const cmdObj = value ? { action, value } : { action };
                let deliveredInstantly = 0;
                if (kioskId === 'ALL') {
                    for (const [id, data] of kiosks.entries()) {
                        if (pushSseToKiosk(id, 'command', cmdObj)) {
                            deliveredInstantly++;
                        } else {
                            data.queuedCommand = cmdObj;
                        }
                    }
                    logEvent('command', 'ALL KIOSKS', `Sent command '${action}' to all kiosks (${deliveredInstantly} instant).`);
                } else {
                    const kiosk = kiosks.get(kioskId);
                    if (!kiosk) return sendJson(res, 404, { success: false, error: 'Kiosk not found' });
                    if (pushSseToKiosk(kioskId, 'command', cmdObj)) {
                        deliveredInstantly = 1;
                    } else {
                        kiosk.queuedCommand = cmdObj;
                    }
                    const label = kiosk.info.customLabel || kiosk.info.kioskName || kiosk.info.machineName;
                    logEvent('command', label, `${deliveredInstantly ? 'Delivered' : 'Queued'} command '${action}'${value ? ` (${value})` : ''}.`);
                }

                return sendJson(res, 200, {
                    success: true,
                    instant: deliveredInstantly > 0,
                    message: deliveredInstantly > 0
                        ? `Command '${action}' delivered live right now!`
                        : `Command '${action}' queued for next check-in.`
                });
            } catch (err) {
                return sendJson(res, 400, { success: false, error: err.message });
            }
        }

        // POST /api/admin/config
        if (req.method === 'POST' && pathname === '/api/admin/config') {
            try {
                const { kioskId, configUpdate } = await readJsonBody(req);
                if (!kioskId || !configUpdate) {
                    return sendJson(res, 400, { success: false, error: 'kioskId and configUpdate are required' });
                }

                // Helper to optimistically reflect pushed settings in portal metadata (never persisting adminPassword)
                const applyToKioskInfo = (info, cfg, isBulk) => {
                    if (!isBulk && typeof cfg.kioskDisplayName === 'string' && cfg.kioskDisplayName.trim()) {
                        info.customLabel = cfg.kioskDisplayName.trim();
                        info.kioskName = cfg.kioskDisplayName.trim();
                    }
                    if (typeof cfg.hotelName === 'string' && cfg.hotelName.trim()) info.hotelName = cfg.hotelName.trim();
                    if (typeof cfg.logoImagePath === 'string') info.logoImagePath = cfg.logoImagePath.trim();
                    if (typeof cfg.homePageUrl === 'string' && cfg.homePageUrl.trim()) info.homePageUrl = cfg.homePageUrl.trim();
                    if (typeof cfg.syncIntervalMinutes === 'number' && cfg.syncIntervalMinutes >= 1) info.syncIntervalMinutes = cfg.syncIntervalMinutes;
                    if (typeof cfg.allowRemoteLiveView === 'boolean') info.allowRemoteLiveView = cfg.allowRemoteLiveView;
                    if (typeof cfg.idleTimeoutSeconds === 'number' && cfg.idleTimeoutSeconds >= 15) info.idleTimeoutSeconds = cfg.idleTimeoutSeconds;
                    if (typeof cfg.enableScreenSaver === 'boolean') info.enableScreenSaver = cfg.enableScreenSaver;
                    if (typeof cfg.lockdownModeEnabled === 'boolean') info.lockdownEnabled = cfg.lockdownModeEnabled;
                    if (typeof cfg.blockBrowserDownloads === 'boolean') info.blockBrowserDownloads = cfg.blockBrowserDownloads;
                    if (typeof cfg.blockDriveAccess === 'boolean') info.blockDriveAccess = cfg.blockDriveAccess;
                    if (typeof cfg.blockUsbStorage === 'boolean') info.blockUsbStorage = cfg.blockUsbStorage;
                    if (typeof cfg.autoResetDownloads === 'boolean') info.autoResetDownloads = cfg.autoResetDownloads;
                    if (typeof cfg.maintenanceModeEnabled === 'boolean') info.maintenanceModeEnabled = cfg.maintenanceModeEnabled;
                    if (typeof cfg.maintenanceMessage === 'string' && cfg.maintenanceMessage.trim()) info.maintenanceMessage = cfg.maintenanceMessage.trim();
                    if (!isBulk && typeof cfg.designatedPrinterName === 'string') info.designatedPrinterName = cfg.designatedPrinterName.trim();
                    if (typeof cfg.showPrintDialog === 'boolean') info.showPrintDialog = cfg.showPrintDialog;
                    if (typeof cfg.filterEnabled === 'boolean') info.filterEnabled = cfg.filterEnabled;
                    if (typeof cfg.blockAdultContent === 'boolean') info.blockAdultContent = cfg.blockAdultContent;
                    if (Array.isArray(cfg.blockedDomains)) info.blockedDomains = cfg.blockedDomains;
                    if (Array.isArray(cfg.blockedKeywords)) info.blockedKeywords = cfg.blockedKeywords;
                    if (Array.isArray(cfg.allowedApps)) info.allowedApps = cfg.allowedApps;
                };

                let deliveredInstantly = 0;
                if (kioskId === 'ALL') {
                    // For fleet-wide pushes, never overwrite individual kiosk names or local printer names
                    const bulkCfg = { ...configUpdate };
                    delete bulkCfg.kioskDisplayName;
                    delete bulkCfg.designatedPrinterName;

                    for (const [id, data] of kiosks.entries()) {
                        if (pushSseToKiosk(id, 'config', bulkCfg)) {
                            deliveredInstantly++;
                        } else {
                            data.queuedConfig = { ...(data.queuedConfig || {}), ...bulkCfg };
                        }
                        applyToKioskInfo(data.info, bulkCfg, true);
                    }
                    scheduleSaveKiosks();
                    logEvent('config', 'ALL KIOSKS', `Pushed remote configuration update to all kiosks (${deliveredInstantly} instant).`);
                } else {
                    const kiosk = kiosks.get(kioskId);
                    if (!kiosk) return sendJson(res, 404, { success: false, error: 'Kiosk not found' });
                    if (pushSseToKiosk(kioskId, 'config', configUpdate)) {
                        deliveredInstantly = 1;
                    } else {
                        kiosk.queuedConfig = { ...(kiosk.queuedConfig || {}), ...configUpdate };
                    }
                    applyToKioskInfo(kiosk.info, configUpdate, false);
                    scheduleSaveKiosks();
                    const label = kiosk.info.customLabel || kiosk.info.kioskName || kiosk.info.machineName;
                    logEvent('config', label, `${deliveredInstantly ? 'Applied' : 'Queued'} remote configuration update.`);
                }

                return sendJson(res, 200, {
                    success: true,
                    instant: deliveredInstantly > 0,
                    message: deliveredInstantly > 0
                        ? 'Configuration pushed live right now!'
                        : 'Configuration queued for next check-in.'
                });
            } catch (err) {
                return sendJson(res, 400, { success: false, error: err.message });
            }
        }

        // POST /api/admin/maintenance (toggle Maintenance Mode ON/OFF per kiosk or ALL)
        if (req.method === 'POST' && pathname === '/api/admin/maintenance') {
            try {
                const { kioskId, enabled, message } = await readJsonBody(req);
                if (!kioskId || typeof enabled !== 'boolean') {
                    return sendJson(res, 400, { success: false, error: 'kioskId and boolean enabled are required' });
                }
                const cleanMsg = String(message || '').trim() || 'Maintenance Mode. Not currently available. Sorry for Inconvenience.';
                const cfgPayload = {
                    maintenanceModeEnabled: enabled,
                    maintenanceMessage: cleanMsg
                };

                let deliveredInstantly = 0;
                if (kioskId === 'ALL') {
                    for (const [id, data] of kiosks.entries()) {
                        if (pushSseToKiosk(id, 'config', cfgPayload)) {
                            deliveredInstantly++;
                        } else {
                            data.queuedConfig = { ...(data.queuedConfig || {}), ...cfgPayload };
                        }
                        data.info.maintenanceModeEnabled = enabled;
                        data.info.maintenanceMessage = cleanMsg;
                    }
                    scheduleSaveKiosks();
                    logEvent('command', 'ALL KIOSKS', `${enabled ? 'Enabled' : 'Disabled'} Maintenance Mode for all kiosks (${deliveredInstantly} instant).`);
                } else {
                    const k = kiosks.get(kioskId);
                    if (!k) return sendJson(res, 404, { success: false, error: 'Kiosk not found' });
                    if (pushSseToKiosk(kioskId, 'config', cfgPayload)) {
                        deliveredInstantly = 1;
                    } else {
                        k.queuedConfig = { ...(k.queuedConfig || {}), ...cfgPayload };
                    }
                    k.info.maintenanceModeEnabled = enabled;
                    k.info.maintenanceMessage = cleanMsg;
                    scheduleSaveKiosks();
                    const label = k.info.customLabel || k.info.kioskName || k.info.machineName;
                    logEvent('command', label, `${enabled ? 'Enabled' : 'Disabled'} Maintenance Mode (${deliveredInstantly ? 'live' : 'queued'}).`);
                }

                return sendJson(res, 200, {
                    success: true,
                    instant: deliveredInstantly > 0,
                    message: enabled
                        ? (deliveredInstantly > 0 ? 'Maintenance Mode activated live!' : 'Maintenance Mode queued for next check-in.')
                        : (deliveredInstantly > 0 ? 'Maintenance Mode turned OFF live!' : 'Exit Maintenance Mode queued for next check-in.')
                });
            } catch (err) {
                return sendJson(res, 400, { success: false, error: err.message });
            }
        }

        // GET /api/admin/update-package (inspect uploaded KioskBiz zip metadata)
        if (req.method === 'GET' && pathname === '/api/admin/update-package') {
            return sendJson(res, 200, getUpdatePackageMeta());
        }

        // POST /api/admin/update-package (upload new KioskBiz publish .zip binary)
        if (req.method === 'POST' && pathname === '/api/admin/update-package') {
            try {
                const buf = await readRawBody(req, MAX_UPDATE_BYTES);
                if (!buf || buf.length < 100) {
                    return sendJson(res, 400, { success: false, error: 'Uploaded file is empty or too small.' });
                }
                // Verify ZIP signature ('PK\x03\x04')
                if (!(buf[0] === 0x50 && buf[1] === 0x4B && buf[2] === 0x03 && buf[3] === 0x04)) {
                    return sendJson(res, 400, { success: false, error: 'Invalid file format. Please upload a valid .zip archive of the publish folder.' });
                }

                const rawFileName = decodeURIComponent(String(req.headers['x-file-name'] || '')).trim();
                const detectedMatch = rawFileName.replace(/\.zip$/i, '').match(/(?:^|[^0-9])v?(\d+\.\d+(?:\.\d+){0,2})(?:[^0-9]|$)/i);
                const version = decodeURIComponent(String(req.headers['x-update-version'] || '')).trim() || (detectedMatch ? detectedMatch[1] : 'custom');
                const fileName = rawFileName || `KioskBiz_v${version}.zip`;
                const notes = decodeURIComponent(String(req.headers['x-update-notes'] || '')).trim();
                const sha256 = crypto.createHash('sha256').update(buf).digest('hex');

                fs.writeFileSync(UPDATE_ZIP_FILE, buf);
                const meta = {
                    version,
                    fileName,
                    notes,
                    sha256,
                    sizeBytes: buf.length,
                    uploadedAt: new Date().toISOString()
                };
                fs.writeFileSync(UPDATE_META_FILE, JSON.stringify(meta, null, 2), 'utf8');
                logEvent('system', 'Portal', `Uploaded KioskBiz update package v${version} (${(buf.length / 1024 / 1024).toFixed(2)} MB).`);

                return sendJson(res, 200, { success: true, package: { available: true, ...meta } });
            } catch (err) {
                return sendJson(res, 400, { success: false, error: err.message });
            }
        }

        // POST /api/admin/kiosks/:id/push-update (triggers 1-click self-update on 1 kiosk or ALL)
        const pushUpdateMatch = pathname.match(/^\/api\/admin\/kiosks\/([^/]+)\/push-update$/);
        if (req.method === 'POST' && pushUpdateMatch) {
            const targetId = decodeURIComponent(pushUpdateMatch[1]);
            const meta = getUpdatePackageMeta();
            if (!meta.available) {
                return sendJson(res, 400, { success: false, error: 'No update package uploaded yet. Upload a KioskBiz .zip first.' });
            }

            const cmdObj = { action: 'self_update', version: meta.version, sha256: meta.sha256 };
            let deliveredInstantly = 0;

            if (targetId === 'ALL') {
                for (const [id, data] of kiosks.entries()) {
                    if (pushSseToKiosk(id, 'command', cmdObj)) {
                        deliveredInstantly++;
                        data.info.lastUpdateStatus = 'sent';
                        data.info.lastUpdateMessage = `Sent v${meta.version} update command...`;
                    } else {
                        data.queuedCommand = cmdObj;
                        data.info.lastUpdateStatus = 'queued';
                        data.info.lastUpdateMessage = `Queued v${meta.version} for next check-in.`;
                    }
                    data.info.lastUpdateAt = new Date().toISOString();
                }
                scheduleSaveKiosks();
                logEvent('command', 'ALL KIOSKS', `Pushed KioskBiz v${meta.version} app update to all kiosks (${deliveredInstantly} instant).`);
            } else {
                const k = kiosks.get(targetId);
                if (!k) return sendJson(res, 404, { success: false, error: 'Kiosk not found' });
                if (pushSseToKiosk(targetId, 'command', cmdObj)) {
                    deliveredInstantly = 1;
                    k.info.lastUpdateStatus = 'sent';
                    k.info.lastUpdateMessage = `Sent v${meta.version} update command...`;
                } else {
                    k.queuedCommand = cmdObj;
                    k.info.lastUpdateStatus = 'queued';
                    k.info.lastUpdateMessage = `Queued v${meta.version} for next check-in.`;
                }
                k.info.lastUpdateAt = new Date().toISOString();
                scheduleSaveKiosks();
                const label = k.info.customLabel || k.info.kioskName || k.info.machineName;
                logEvent('command', label, `${deliveredInstantly ? 'Delivered' : 'Queued'} KioskBiz v${meta.version} 1-click app update.`);
            }

            return sendJson(res, 200, {
                success: true,
                instant: deliveredInstantly > 0,
                message: deliveredInstantly > 0
                    ? `Update v${meta.version} pushed live! Kiosk(s) will show Maintenance Mode and restart automatically.`
                    : `Update v${meta.version} queued for next check-in.`
            });
        }

        // GET /api/admin/events
        if (req.method === 'GET' && pathname === '/api/admin/events') {
            return sendJson(res, 200, events);
        }

        // GET /api/admin/usage (filtered usage history + summary analytics)
        if (req.method === 'GET' && pathname === '/api/admin/usage') {
            const filtered = filterUsageLogs(query);
            const summary = buildUsageSummary(filtered);
            const limit = Math.max(50, Math.min(1000, parseInt(query.get('limit') || '300', 10) || 300));
            return sendJson(res, 200, {
                summary,
                logs: filtered.slice(0, limit)
            });
        }

        // GET /api/admin/usage/export (CSV download for Excel)
        if (req.method === 'GET' && pathname === '/api/admin/usage/export') {
            const filtered = filterUsageLogs(query);
            const header = ['Timestamp', 'Kiosk', 'Hotel', 'Event Type', 'Domain / Category', 'Details', 'Duration (s)'];
            const rows = [header.join(',')];
            for (const item of filtered) {
                rows.push([
                    csvEscape(item.timestamp),
                    csvEscape(item.kioskName),
                    csvEscape(item.hotelName),
                    csvEscape(item.type),
                    csvEscape(item.domain),
                    csvEscape(item.detail),
                    csvEscape(item.durationSeconds || '')
                ].join(','));
            }
            const csv = '\uFEFF' + rows.join('\r\n');
            res.writeHead(200, {
                'Content-Type': 'text/csv; charset=utf-8',
                'Content-Disposition': `attachment; filename="kioskbiz_usage_${new Date().toISOString().slice(0, 10)}.csv"`,
                'Cache-Control': 'no-store'
            });
            res.end(csv);
            return;
        }

        // POST /api/admin/usage/flush (asks online kiosks to flush buffered usage logs immediately via SSE)
        if (req.method === 'POST' && pathname === '/api/admin/usage/flush') {
            let pushedCount = 0;
            for (const [id] of kiosks.entries()) {
                if (pushSseToKiosk(id, 'flush_usage', { requestedAt: Date.now() })) {
                    pushedCount++;
                }
            }
            return sendJson(res, 200, { success: true, pushedCount });
        }

        // DELETE /api/admin/usage (clear stored usage history)
        if (req.method === 'DELETE' && pathname === '/api/admin/usage') {
            usageLogs = [];
            try { fs.writeFileSync(USAGE_FILE, '[]', 'utf8'); } catch { }
            logEvent('system', 'Portal', 'Usage history log cleared by admin.');
            return sendJson(res, 200, { success: true });
        }

        // GET /api/admin/settings
        if (req.method === 'GET' && pathname === '/api/admin/settings') {
            const defaultMins = portalConfig.defaultSyncIntervalMinutes || 30;
            const refreshSec = typeof portalConfig.dashboardRefreshSeconds === 'number'
                ? portalConfig.dashboardRefreshSeconds
                : defaultMins * 60;
            return sendJson(res, 200, {
                adminUsername: portalConfig.adminUsername,
                kioskApiKey: portalConfig.kioskApiKey,
                defaultSyncIntervalMinutes: defaultMins,
                dashboardRefreshSeconds: refreshSec,
                port: PORT
            });
        }

        // POST /api/admin/settings
        if (req.method === 'POST' && pathname === '/api/admin/settings') {
            try {
                const { adminUsername, newAdminPassword, kioskApiKey, defaultSyncIntervalMinutes, dashboardRefreshSeconds } = await readJsonBody(req);
                if (adminUsername && String(adminUsername).trim()) {
                    portalConfig.adminUsername = String(adminUsername).trim();
                }
                if (newAdminPassword && String(newAdminPassword).length >= 4) {
                    portalConfig.adminPasswordHash = hashPassword(String(newAdminPassword));
                }
                if (kioskApiKey && String(kioskApiKey).trim()) {
                    portalConfig.kioskApiKey = String(kioskApiKey).trim();
                }
                if (defaultSyncIntervalMinutes) {
                    const m = Math.max(1, Math.min(1440, parseInt(defaultSyncIntervalMinutes, 10) || 30));
                    portalConfig.defaultSyncIntervalMinutes = m;
                }
                if (dashboardRefreshSeconds !== undefined && dashboardRefreshSeconds !== null) {
                    const s = Math.max(0, Math.min(86400, parseInt(dashboardRefreshSeconds, 10) || 0));
                    portalConfig.dashboardRefreshSeconds = s;
                }
                savePortalConfig(portalConfig);
                logEvent('system', 'Portal', 'Portal security & interval settings updated.');
                return sendJson(res, 200, { success: true, message: 'Portal settings saved.' });
            } catch (err) {
                return sendJson(res, 400, { success: false, error: err.message });
            }
        }

        return sendJson(res, 404, { success: false, error: 'Unknown admin API endpoint' });
    }

    // ---------- Static Frontend Files ----------
    if (pathname === '/favicon.ico') {
        const pngFavicon = path.join(PUBLIC_DIR, 'favicon.png');
        if (fs.existsSync(pngFavicon)) {
            return serveStaticFile(res, pngFavicon);
        }
    }
    let staticPath = pathname === '/' ? '/index.html' : pathname;
    staticPath = path.normalize(staticPath).replace(/^(\.\.[/\\])+/, '');
    const fullPath = path.join(PUBLIC_DIR, staticPath);
    if (fullPath.startsWith(PUBLIC_DIR) && fs.existsSync(fullPath) && fs.statSync(fullPath).isFile()) {
        return serveStaticFile(res, fullPath);
    }

    res.writeHead(404, { 'Content-Type': 'text/plain' });
    res.end('404 Not Found');
});

server.listen(PORT, HOST, () => {
    console.log('==============================================================');
    console.log(' KioskBiz Fleet Monitoring Portal v2.0 is RUNNING!');
    console.log(` Local URL          : http://localhost:${PORT}`);
    console.log(` Network URL        : http://<THIS_SERVER_IP>:${PORT}`);
    console.log(` Default Admin User : ${portalConfig.adminUsername}`);
    console.log(` Kiosk API Key      : ${portalConfig.kioskApiKey}`);
    console.log('==============================================================');
});
