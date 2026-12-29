let kiosksData = [];
let activeTab = 'dashboard';
let pollTimer = null;

// Live Modal state
let liveModalKioskId = null;
let liveModalBurstActive = false;
let liveModalTimer = null;
let liveModalInFlight = false;
let liveLastBlobUrl = null;

// Live Wall state
let wallLiveBurstActive = false;
let wallTimer = null;
let wallInFlight = new Set();

// ---------- Utilities ----------

function escapeHtml(str) {
    return (str || '').toString()
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;');
}

let toastTimeout = null;
function showToast(msg) {
    const el = document.getElementById('toast');
    el.textContent = msg;
    el.classList.remove('hidden');
    clearTimeout(toastTimeout);
    toastTimeout = setTimeout(() => el.classList.add('hidden'), 3200);
}

function formatTimeAgo(isoStr) {
    if (!isoStr) return 'Never';
    const diffSec = Math.max(0, Math.floor((Date.now() - Date.parse(isoStr)) / 1000));
    if (diffSec < 5) return 'Just now';
    if (diffSec < 60) return `${diffSec}s ago`;
    if (diffSec < 3600) return `${Math.floor(diffSec / 60)}m ago`;
    return new Date(isoStr).toLocaleString();
}

function formatUptime(mins) {
    if (!mins && mins !== 0) return '—';
    const h = Math.floor(mins / 60);
    const m = mins % 60;
    return h > 0 ? `${h}h ${m}m` : `${m}m`;
}

async function apiFetch(url, options = {}) {
    const res = await fetch(url, {
        credentials: 'same-origin',
        ...options
    });
    if (res.status === 401 && !url.startsWith('/api/auth/')) {
        showLoginView();
        throw new Error('Session expired');
    }
    return res;
}

// ---------- Auth Flow ----------

async function checkAuth() {
    try {
        const res = await fetch('/api/auth/me', { credentials: 'same-origin' });
        const data = await res.json();
        if (data.authenticated) {
            showAppShell(data.username);
        } else {
            showLoginView();
        }
    } catch {
        showLoginView();
    }
}

function showLoginView() {
    stopPolling();
    closeLiveModal();
    document.getElementById('appShell').classList.add('hidden');
    document.getElementById('loginView').classList.remove('hidden');
}

function setPortalRefreshDropdown(sec, persistLocal = true) {
    const sel = document.getElementById('selPortalRefresh');
    if (!sel) return;
    const cleanSec = Math.max(0, Math.min(86400, parseInt(sec, 10) || 0));
    const strVal = String(cleanSec);
    if (!Array.from(sel.options).some(o => o.value === strVal)) {
        const opt = document.createElement('option');
        opt.value = strVal;
        opt.textContent = cleanSec === 0
            ? 'Page Refresh: Manual'
            : (cleanSec >= 60 && cleanSec % 60 === 0 ? `Page Refresh: ${cleanSec / 60} min` : `Page Refresh: ${cleanSec}s`);
        sel.appendChild(opt);
    }
    sel.value = strVal;
    if (persistLocal) {
        try { localStorage.setItem('kioskbiz_portal_refresh_sec', strVal); } catch { }
    }
    startPolling();
}

function showAppShell(username) {
    document.getElementById('lblAdminUser').textContent = username || 'admin';
    document.getElementById('loginView').classList.add('hidden');
    document.getElementById('appShell').classList.remove('hidden');
    try {
        const saved = localStorage.getItem('kioskbiz_portal_refresh_sec');
        if (saved !== null) setPortalRefreshDropdown(saved, false);
        else startPolling();
    } catch {
        startPolling();
    }
    fetchKiosks();
    fetchSettings();
}

document.getElementById('loginForm').addEventListener('submit', async (e) => {
    e.preventDefault();
    const errEl = document.getElementById('loginError');
    errEl.classList.add('hidden');

    const username = document.getElementById('loginUser').value.trim();
    const password = document.getElementById('loginPass').value;

    try {
        const res = await fetch('/api/auth/login', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            credentials: 'same-origin',
            body: JSON.stringify({ username, password })
        });
        const data = await res.json();
        if (res.ok && data.success) {
            document.getElementById('loginPass').value = '';
            showAppShell(data.username);
        } else {
            errEl.textContent = data.error || 'Login failed';
            errEl.classList.remove('hidden');
        }
    } catch (err) {
        errEl.textContent = 'Cannot reach portal server: ' + err.message;
        errEl.classList.remove('hidden');
    }
});

document.getElementById('btnLogout').addEventListener('click', async () => {
    await fetch('/api/auth/logout', { method: 'POST', credentials: 'same-origin' });
    showLoginView();
});

// ---------- Navigation Tabs ----------

document.querySelectorAll('.nav-tab').forEach(btn => {
    btn.addEventListener('click', () => switchTab(btn.dataset.tab));
});

function switchTab(tab) {
    activeTab = tab;
    document.querySelectorAll('.nav-tab').forEach(b => b.classList.toggle('active', b.dataset.tab === tab));
    ['dashboard', 'livewall', 'usage', 'updates', 'events', 'setup'].forEach(t => {
        document.getElementById(`tab-${t}`).classList.toggle('hidden', t !== tab);
    });

    if (tab === 'livewall') {
        startLiveWall();
    } else {
        stopLiveWall();
    }

    if (tab === 'usage') {
        populateUsageKioskDropdown();
        fetchUsageHistory();
    }
    if (tab === 'updates') {
        fetchUpdatePackageInfo();
        renderUpdatesTable();
    }
    if (tab === 'events') fetchEvents();
    if (tab === 'setup') fetchSettings();
}

// ---------- Polling & Dashboard ----------

function startPolling() {
    stopPolling();
    const sel = document.getElementById('selPortalRefresh');
    const sec = parseInt(sel ? sel.value : '60', 10);
    if (sec > 0) {
        pollTimer = setInterval(() => fetchKiosks(false), sec * 1000);
    }
}

document.getElementById('selPortalRefresh').addEventListener('change', async () => {
    const sec = parseInt(document.getElementById('selPortalRefresh').value, 10) || 0;
    setPortalRefreshDropdown(sec, true);
    try {
        await apiFetch('/api/admin/settings', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ dashboardRefreshSeconds: sec })
        });
    } catch { }
    showToast(sec === 0 ? 'Page Refresh set to Manual (saved).' : `Page Refresh set to every ${sec >= 60 ? (sec / 60) + ' min' : sec + 's'} (saved).`);
});

function stopPolling() {
    if (pollTimer) clearInterval(pollTimer);
    pollTimer = null;
    stopLiveWall();
}

async function fetchKiosks(showNotice = false) {
    try {
        const res = await apiFetch('/api/admin/kiosks');
        kiosksData = await res.json();
        renderDashboard();
        if (activeTab === 'livewall') {
            renderLiveWallStructure();
            refreshAllWallSnapshots(false);
        }
        if (activeTab === 'updates') {
            renderUpdatesTable();
        }
        if (liveModalKioskId) updateLiveModalTelemetry();
        if (showNotice) showToast('Dashboard refreshed.');
    } catch (err) {
        console.error('Error fetching kiosks:', err);
    }
}

async function pushGlobalInterval() {
    const mins = parseInt(document.getElementById('txtGlobalIntervalMins').value, 10);
    if (!mins || mins < 1 || mins > 1440) {
        return showToast('Enter a valid interval between 1 and 1440 minutes.');
    }
    if (!confirm(`Set check-in & screen update interval to every ${mins} minute(s) for ALL connected kiosks?\n\n(Note: Each kiosk will apply the new interval on its next check-in.)`)) {
        return;
    }
    try {
        const res = await apiFetch('/api/admin/config', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kioskId: 'ALL', configUpdate: { syncIntervalMinutes: mins } })
        });
        const data = await res.json();
        const refreshSec = mins * 60;
        await apiFetch('/api/admin/settings', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ defaultSyncIntervalMinutes: mins, dashboardRefreshSeconds: refreshSec })
        });
        setPortalRefreshDropdown(refreshSec, true);
        showToast(data.message || `All kiosks & page refresh updated to every ${mins} min.`);
    } catch (err) {
        showToast('Failed to update interval: ' + err.message);
    }
}

document.getElementById('txtSearch').addEventListener('input', renderDashboard);
document.getElementById('selStatus').addEventListener('change', renderDashboard);

function renderDashboard() {
    const total = kiosksData.length;
    const onlineList = kiosksData.filter(k => k.isOnline);
    const onlineCount = onlineList.length;
    const offlineCount = total - onlineCount;
    const screensaverCount = onlineList.filter(k => k.screenSaverActive).length;
    const activeUseCount = onlineCount - screensaverCount;

    document.getElementById('kpiTotal').textContent = total;
    document.getElementById('kpiOnline').textContent = onlineCount;
    document.getElementById('kpiOffline').textContent = offlineCount;
    document.getElementById('kpiState').textContent = `${activeUseCount} / ${screensaverCount}`;

    const q = document.getElementById('txtSearch').value.trim().toLowerCase();
    const statusFilter = document.getElementById('selStatus').value;

    const filtered = kiosksData.filter(k => {
        if (statusFilter === 'online' && !k.isOnline) return false;
        if (statusFilter === 'offline' && k.isOnline) return false;
        if (q) {
            const hay = `${k.displayName} ${k.machineName} ${k.hotelName} ${k.ipAddress} ${k.localIp} ${k.currentUrl}`.toLowerCase();
            if (!hay.includes(q)) return false;
        }
        return true;
    });

    const tbody = document.getElementById('kioskTableBody');
    if (filtered.length === 0) {
        tbody.innerHTML = `<tr><td colspan="9" style="text-align:center; padding:36px; color:#94a3b8;">
            ${total === 0
                ? 'No kiosks connected yet. Open <strong>Connect Kiosk &amp; Settings</strong> tab to pair your first KioskBiz computer.'
                : 'No kiosks match your current search/filter.'}
        </td></tr>`;
        return;
    }

    tbody.innerHTML = filtered.map(k => {
        const statusBadge = !k.isOnline
            ? '<span class="badge badge-offline">● Offline</span>'
            : k.maintenanceModeEnabled
                ? '<span class="badge badge-locked">● Maintenance</span>'
                : k.screenSaverActive
                    ? '<span class="badge badge-idle">● Screensaver</span>'
                    : '<span class="badge badge-online">● Online</span>';

        const modeBadge = k.lockdownEnabled
            ? '<span class="badge badge-locked">Locked</span>'
            : '<span class="badge badge-unlocked">Unlocked</span>';

        const thumbUrl = k.hasScreenFrame
            ? `/api/admin/kiosks/${encodeURIComponent(k.kioskId)}/screen?t=${encodeURIComponent(k.lastFrameAt || '')}`
            : '';

        const thumbHtml = k.hasScreenFrame
            ? `<img src="${thumbUrl}" alt="preview"><div class="thumb-hover">LIVE VIEW</div>`
            : `<span>No Preview</span><div class="thumb-hover">LIVE VIEW</div>`;

        return `<tr>
            <td>
                <div class="thumb-box" onclick="openLiveModal('${escapeHtml(k.kioskId)}')" title="Open Live View">
                    ${thumbHtml}
                </div>
            </td>
            <td>${statusBadge}</td>
            <td>
                <div class="kiosk-name">${escapeHtml(k.displayName)}</div>
                <div class="kiosk-meta">${escapeHtml(k.machineName)} · v${escapeHtml(k.version || '?')} · Every ${k.syncIntervalMinutes || 30}m</div>
            </td>
            <td>${escapeHtml(k.hotelName)}</td>
            <td>
                <div><code>${escapeHtml(k.localIp || k.ipAddress)}</code></div>
                <div class="kiosk-meta">${escapeHtml(k.loggedInUser || '—')}</div>
            </td>
            <td>${modeBadge}</td>
            <td class="url-cell">
                <div style="font-size:11px; color:#94a3b8;">${escapeHtml(k.activeTab || 'Web Browser')}</div>
                ${k.currentUrl
                    ? `<a href="${escapeHtml(k.currentUrl)}" target="_blank" title="${escapeHtml(k.currentUrl)}">${escapeHtml(k.currentUrl)}</a>`
                    : '<span style="color:#64748b;">—</span>'}
            </td>
            <td style="white-space:nowrap; color:#94a3b8; font-size:12px;">${formatTimeAgo(k.lastSeen)}</td>
            <td>
                <div class="actions-cell">
                    <button class="btn btn-green btn-sm" onclick="openLiveModal('${escapeHtml(k.kioskId)}')" title="Open Real-Time Live View">Live View</button>
                    <button class="btn btn-primary btn-sm" onclick="openConfigModal('${escapeHtml(k.kioskId)}')" title="Remote Config">Config</button>
                    <button class="btn ${k.maintenanceModeEnabled ? 'btn-green' : 'btn-amber'} btn-sm" onclick="toggleKioskMaintenance('${escapeHtml(k.kioskId)}')" title="${k.maintenanceModeEnabled ? 'Turn Maintenance Mode OFF' : 'Turn Maintenance Mode ON'}">${k.maintenanceModeEnabled ? 'Exit Maint.' : 'Maint.'}</button>
                    <button class="btn btn-amber btn-sm" onclick="sendCommand('${escapeHtml(k.kioskId)}', 'reset_session')" title="Clear Guest Session">Reset</button>
                    <button class="btn btn-magenta btn-sm" onclick="sendCommand('${escapeHtml(k.kioskId)}', 'restart_app')" title="Close and relaunch KioskBiz app only">Reboot APP</button>
                    <button class="btn btn-red btn-sm" onclick="sendCommand('${escapeHtml(k.kioskId)}', 'restart_pc')" title="Restart the Windows computer">Restart CPU</button>
                    ${!k.isOnline ? `<button class="btn btn-outline btn-sm" onclick="deleteKiosk('${escapeHtml(k.kioskId)}')" title="Remove Offline Kiosk">✕</button>` : ''}
                </div>
            </td>
        </tr>`;
    }).join('');
}

// ---------- Multi-Screen Live Wall ----------

document.getElementById('selWallCols').addEventListener('change', (e) => {
    const grid = document.getElementById('liveWallGrid');
    grid.className = 'wall-grid' + (e.target.value !== '2' ? ` cols-${e.target.value}` : '');
});

document.getElementById('btnToggleWallLiveBurst').addEventListener('click', () => {
    wallLiveBurstActive = !wallLiveBurstActive;
    const btn = document.getElementById('btnToggleWallLiveBurst');
    if (wallLiveBurstActive) {
        btn.textContent = 'Stop Fast Live Burst';
        btn.className = 'btn btn-red btn-sm';
        pingAndRefreshWall();
        clearInterval(wallTimer);
        wallTimer = setInterval(pingAndRefreshWall, 3500);
        showToast('Fast Live Burst enabled (3s). Remember to turn off when done to save ngrok quota.');
    } else {
        btn.textContent = 'Enable Fast Live Burst (3s)';
        btn.className = 'btn btn-outline btn-sm';
        clearInterval(wallTimer);
        wallTimer = null;
        showToast('Returned to scheduled interval snapshots.');
    }
});

function startLiveWall() {
    stopLiveWall();
    renderLiveWallStructure();
    refreshAllWallSnapshots(false);
}

function stopLiveWall() {
    wallLiveBurstActive = false;
    const btn = document.getElementById('btnToggleWallLiveBurst');
    if (btn) {
        btn.textContent = 'Enable Fast Live Burst (3s)';
        btn.className = 'btn btn-outline btn-sm';
    }
    if (wallTimer) clearInterval(wallTimer);
    wallTimer = null;
}

function renderLiveWallStructure() {
    const grid = document.getElementById('liveWallGrid');
    if (kiosksData.length === 0) {
        grid.innerHTML = '<div class="card" style="padding:40px; text-align:center; color:#94a3b8; grid-column:1/-1;">No kiosks registered yet.</div>';
        return;
    }

    const existingIds = Array.from(grid.querySelectorAll('[data-wall-id]')).map(el => el.dataset.wallId);
    const desiredIds = kiosksData.map(k => k.kioskId);
    const needsRebuild = existingIds.length !== desiredIds.length || existingIds.some((id, idx) => id !== desiredIds[idx]);

    if (needsRebuild) {
        grid.innerHTML = kiosksData.map(k => `
            <div class="wall-card ${k.isOnline ? 'online' : ''}" data-wall-id="${escapeHtml(k.kioskId)}">
                <div class="wall-header">
                    <div>
                        <strong style="font-size:14px;">${escapeHtml(k.displayName)}</strong>
                        <span style="font-size:11px; color:#94a3b8; margin-left:6px;">${escapeHtml(k.hotelName)}</span>
                    </div>
                    <span class="wall-status-slot"></span>
                </div>
                <div class="wall-screen" onclick="openLiveModal('${escapeHtml(k.kioskId)}')">
                    <img class="wall-img hidden" alt="kiosk screen">
                    <div class="wall-placeholder">Waiting for first scheduled snapshot...</div>
                </div>
                <div class="wall-footer">
                    <span class="wall-url" style="overflow:hidden; text-overflow:ellipsis; white-space:nowrap; max-width:65%;">—</span>
                    <button class="btn btn-primary btn-sm" onclick="openLiveModal('${escapeHtml(k.kioskId)}')">View &amp; Control</button>
                </div>
            </div>
        `).join('');
    }

    kiosksData.forEach(k => {
        const card = grid.querySelector(`[data-wall-id="${CSS.escape(k.kioskId)}"]`);
        if (!card) return;
        card.classList.toggle('online', !!k.isOnline);
        const badgeSlot = card.querySelector('.wall-status-slot');
        badgeSlot.innerHTML = !k.isOnline
            ? '<span class="badge badge-offline">● Offline</span>'
            : k.screenSaverActive
                ? `<span class="badge badge-idle">● Screensaver · ${k.syncIntervalMinutes || 30}m</span>`
                : `<span class="badge badge-online">● Online · ${k.syncIntervalMinutes || 30}m</span>`;
        const urlSlot = card.querySelector('.wall-url');
        const ageTxt = k.lastFrameAt ? `Snapshot ${formatTimeAgo(k.lastFrameAt)}` : 'No snapshot yet';
        urlSlot.textContent = k.isOnline ? `${ageTxt} · ${k.currentUrl || k.activeTab || ''}` : `Offline · Last seen ${formatTimeAgo(k.lastSeen)}`;
    });
}

function refreshAllWallSnapshots(showNotice = true) {
    for (const k of kiosksData) {
        if (!k.hasScreenFrame) continue;
        if (wallInFlight.has(k.kioskId)) continue;
        wallInFlight.add(k.kioskId);
        refreshWallCardImage(k.kioskId, false).finally(() => wallInFlight.delete(k.kioskId));
    }
    if (showNotice) showToast('Wall snapshots refreshed.');
}

async function fetchAllWallLiveNow() {
    try {
        showToast('Requesting instant live capture from all online kiosks...');
        const res = await apiFetch('/api/admin/kiosks/ALL/capture-now', { method: 'POST' });
        const data = await res.json();
        setTimeout(() => {
            for (const k of kiosksData) {
                if (!k.isOnline) continue;
                refreshWallCardImage(k.kioskId, false);
            }
            showToast(data.pushedCount > 0 ? `Live screens updated for ${data.pushedCount} kiosk(s)!` : 'Refreshed latest snapshots.');
        }, 1600);
    } catch (err) {
        showToast('Live fetch failed: ' + err.message);
    }
}

async function pingAndRefreshWall() {
    if (!wallLiveBurstActive || activeTab !== 'livewall') return;
    try {
        await apiFetch('/api/admin/live-ping', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kioskId: 'ALL' })
        });
    } catch { return; }

    for (const k of kiosksData) {
        if (!k.isOnline || !k.allowRemoteLiveView) continue;
        if (wallInFlight.has(k.kioskId)) continue;
        wallInFlight.add(k.kioskId);
        refreshWallCardImage(k.kioskId, true).finally(() => wallInFlight.delete(k.kioskId));
    }
}

async function refreshWallCardImage(kioskId, liveMode = false) {
    const card = document.querySelector(`[data-wall-id="${CSS.escape(kioskId)}"]`);
    if (!card) return;
    try {
        const url = `/api/admin/kiosks/${encodeURIComponent(kioskId)}/screen?${liveMode ? 'live=1&' : ''}t=${Date.now()}`;
        const res = await apiFetch(url);
        if (!res.ok) return;
        const blob = await res.blob();
        const blobUrl = URL.createObjectURL(blob);
        const img = card.querySelector('.wall-img');
        const placeholder = card.querySelector('.wall-placeholder');
        if (img.dataset.prevUrl) URL.revokeObjectURL(img.dataset.prevUrl);
        img.dataset.prevUrl = blobUrl;
        img.src = blobUrl;
        img.classList.remove('hidden');
        placeholder.classList.add('hidden');
    } catch { }
}

// ---------- Full Live View Modal ----------

function openLiveModal(kioskId) {
    liveModalKioskId = kioskId;
    liveModalBurstActive = false;
    const btn = document.getElementById('btnLivePause');
    btn.textContent = 'Continuous Live (3s)';
    btn.className = 'btn btn-outline btn-sm';
    document.getElementById('liveModalBadge').innerHTML = '<span class="pulse-dot"></span> FETCHING LIVE...';
    document.getElementById('liveModalImg').classList.add('hidden');
    document.getElementById('liveModalPlaceholder').classList.remove('hidden');
    document.getElementById('liveFrameMeta').textContent = 'Fetching live screen right now...';
    document.getElementById('liveModal').classList.remove('hidden');

    updateLiveModalTelemetry();
    // Show cached snapshot immediately if available, AND trigger an instant fresh live capture right now!
    pollLiveModalFrame(false);
    fetchLiveModalNow();
}

function closeLiveModal() {
    liveModalKioskId = null;
    liveModalBurstActive = false;
    clearInterval(liveModalTimer);
    liveModalTimer = null;
    document.getElementById('liveModal').classList.add('hidden');
    if (liveLastBlobUrl) {
        URL.revokeObjectURL(liveLastBlobUrl);
        liveLastBlobUrl = null;
    }
}

async function fetchLiveModalNow() {
    const targetId = liveModalKioskId;
    if (!targetId) return;

    document.getElementById('liveModalBadge').innerHTML = '<span class="pulse-dot"></span> FETCHING LIVE...';
    document.getElementById('liveFrameMeta').textContent = 'Requesting fresh live screenshot from kiosk...';

    try {
        const res = await apiFetch(`/api/admin/kiosks/${encodeURIComponent(targetId)}/capture-now`, { method: 'POST' });
        const data = await res.json();
        const requestedAt = data.requestedAt || Date.now();

        if (!data.instant) {
            document.getElementById('liveModalBadge').innerHTML = 'SNAPSHOT VIEW';
            await pollLiveModalFrame(false);
            return;
        }

        // Wait briefly for the kiosk's brand-new JPEG upload (typically arrives in ~0.5 - 1.5s)
        for (let attempt = 0; attempt < 8; attempt++) {
            if (liveModalKioskId !== targetId) return;
            await new Promise(r => setTimeout(r, 600));
            const updatedAt = await pollLiveModalFrame(false);
            if (updatedAt && updatedAt >= requestedAt - 1000) {
                document.getElementById('liveModalBadge').innerHTML = '<span class="pulse-dot"></span> LIVE SNAPSHOT';
                // Also refresh dashboard thumbnail silently
                fetchKiosks(false);
                return;
            }
        }
        document.getElementById('liveModalBadge').innerHTML = 'SNAPSHOT VIEW';
    } catch (err) {
        document.getElementById('liveModalBadge').innerHTML = 'SNAPSHOT VIEW';
        document.getElementById('liveFrameMeta').textContent = 'Could not trigger instant capture: ' + err.message;
    }
}

function toggleLiveBurst() {
    liveModalBurstActive = !liveModalBurstActive;
    const btn = document.getElementById('btnLivePause');
    if (liveModalBurstActive) {
        btn.textContent = 'Stop Continuous Live';
        btn.className = 'btn btn-red btn-sm';
        document.getElementById('liveModalBadge').innerHTML = '<span class="pulse-dot"></span> LIVE STREAM (3s)';
        const triggerAndFetch = async () => {
            if (!liveModalKioskId || !liveModalBurstActive) return;
            try {
                await apiFetch(`/api/admin/kiosks/${encodeURIComponent(liveModalKioskId)}/capture-now`, { method: 'POST' });
            } catch { }
            setTimeout(() => { if (liveModalKioskId && liveModalBurstActive) pollLiveModalFrame(true); }, 900);
        };
        triggerAndFetch();
        clearInterval(liveModalTimer);
        liveModalTimer = setInterval(triggerAndFetch, 3000);
    } else {
        btn.textContent = 'Continuous Live (3s)';
        btn.className = 'btn btn-outline btn-sm';
        document.getElementById('liveModalBadge').innerHTML = 'LIVE SNAPSHOT';
        clearInterval(liveModalTimer);
        liveModalTimer = null;
    }
}

function toggleLiveFullscreen() {
    const stage = document.getElementById('liveStage');
    if (!document.fullscreenElement) {
        stage.requestFullscreen?.();
    } else {
        document.exitFullscreen?.();
    }
}

function downloadLiveSnapshot() {
    if (!liveLastBlobUrl) return showToast('No screen frame captured yet.');
    const k = kiosksData.find(x => x.kioskId === liveModalKioskId);
    const name = (k?.displayName || 'kiosk').replace(/[^a-z0-9_-]/gi, '_');
    const a = document.createElement('a');
    a.href = liveLastBlobUrl;
    a.download = `${name}_snapshot_${new Date().toISOString().replace(/[:.]/g, '-')}.jpg`;
    a.click();
}

function updateLiveModalTelemetry() {
    const k = kiosksData.find(x => x.kioskId === liveModalKioskId);
    if (!k) return;
    document.getElementById('liveModalTitle').textContent = `${k.displayName} (${k.hotelName})`;
    document.getElementById('lvStatus').innerHTML = !k.isOnline
        ? '<span style="color:#f87171;">Offline</span>'
        : k.maintenanceModeEnabled
            ? '<span style="color:#fbbf24;">Maintenance Mode</span>'
            : k.screenSaverActive
                ? '<span style="color:#c4b5fd;">Screensaver Active</span>'
                : '<span style="color:#34d399;">Online · Active</span>';
    const maintBtn = document.getElementById('btnLiveMaintToggle');
    if (maintBtn) {
        maintBtn.textContent = k.maintenanceModeEnabled ? 'Exit Maint.' : 'Maintenance';
        maintBtn.className = k.maintenanceModeEnabled ? 'btn btn-green btn-sm' : 'btn btn-amber btn-sm';
    }
    document.getElementById('lvInterval').textContent = `Every ${k.syncIntervalMinutes || 30} min`;
    document.getElementById('lvMachine').textContent = k.machineName || '—';
    document.getElementById('lvHotel').textContent = k.hotelName || '—';
    document.getElementById('lvUser').textContent = k.loggedInUser || '—';
    document.getElementById('lvIp').textContent = `${k.localIp || '—'} / ${k.ipAddress || '—'}`;
    document.getElementById('lvTab').textContent = k.activeTab || 'Web Browser';
    document.getElementById('lvLockdown').textContent = k.lockdownEnabled ? 'Enabled (Locked)' : 'Disabled';
    document.getElementById('lvHealth').textContent = `${formatUptime(k.uptimeMinutes)} · ${k.memoryUsageMb || 0} MB`;
    document.getElementById('liveUrlFooter').textContent = k.currentUrl || '';
}

async function pollLiveModalFrame(liveMode = false) {
    if (!liveModalKioskId || liveModalInFlight) return 0;
    liveModalInFlight = true;
    try {
        const res = await apiFetch(`/api/admin/kiosks/${encodeURIComponent(liveModalKioskId)}/screen?${liveMode ? 'live=1&' : ''}t=${Date.now()}`);
        if (res.ok) {
            const updatedAt = parseInt(res.headers.get('X-Frame-Updated-At') || '0', 10);
            const blob = await res.blob();
            const blobUrl = URL.createObjectURL(blob);
            const img = document.getElementById('liveModalImg');
            img.src = blobUrl;
            img.classList.remove('hidden');
            document.getElementById('liveModalPlaceholder').classList.add('hidden');
            if (liveLastBlobUrl) URL.revokeObjectURL(liveLastBlobUrl);
            liveLastBlobUrl = blobUrl;

            const ageTxt = updatedAt ? formatTimeAgo(new Date(updatedAt).toISOString()) : 'Just now';
            const kb = Math.round(blob.size / 1024);
            document.getElementById('liveFrameMeta').textContent = `Captured ${ageTxt} · ${kb} KB JPEG${liveMode ? ' · Continuous Live (3s)' : ''}`;
            return updatedAt;
        } else {
            const k = kiosksData.find(x => x.kioskId === liveModalKioskId);
            if (k && !k.isOnline) {
                document.getElementById('liveFrameMeta').textContent = 'Kiosk is offline — waiting for next check-in...';
            } else if (k && !k.allowRemoteLiveView) {
                document.getElementById('liveFrameMeta').textContent = 'Screen snapshots are disabled on this kiosk in Admin Settings.';
            } else {
                document.getElementById('liveFrameMeta').textContent = 'Waiting for live screenshot from kiosk...';
            }
            return 0;
        }
    } catch { return 0; }
    finally {
        liveModalInFlight = false;
    }
}

function sendLiveCommand(action) {
    if (!liveModalKioskId) return;
    sendCommand(liveModalKioskId, action);
}

function sendLiveNavigate() {
    if (!liveModalKioskId) return;
    const url = document.getElementById('txtRemoteNavUrl').value.trim();
    if (!url) return showToast('Enter a URL first.');
    sendCommand(liveModalKioskId, 'navigate', url, true);
    document.getElementById('txtRemoteNavUrl').value = '';
}

function openConfigForLiveKiosk() {
    if (!liveModalKioskId) return;
    openConfigModal(liveModalKioskId);
}

function toggleLiveMaintenance() {
    if (!liveModalKioskId) return;
    toggleKioskMaintenance(liveModalKioskId);
}

function pushLiveAppUpdate() {
    if (!liveModalKioskId) return;
    pushAppUpdate(liveModalKioskId);
}

// ---------- Maintenance Mode & 1-Click App Updates ----------

let currentUpdatePackage = { available: false };

async function toggleKioskMaintenance(kioskId) {
    const k = kiosksData.find(x => x.kioskId === kioskId);
    if (!k) return;
    const enabling = !k.maintenanceModeEnabled;
    let message = k.maintenanceMessage || 'Maintenance Mode. Not currently available. Sorry for Inconvenience.';
    if (enabling) {
        const entered = prompt('Enter Maintenance Mode message to show on kiosk screen:', message);
        if (entered === null) return;
        message = entered.trim() || message;
    } else if (!confirm(`Turn OFF Maintenance Mode on "${k.displayName}" and return it to guest use?`)) {
        return;
    }
    await applyMaintenanceMode(kioskId, enabling, message);
}

async function setMaintenanceModeFromPanel(enabled) {
    const targetId = document.getElementById('selMaintTarget')?.value || 'ALL';
    const message = (document.getElementById('txtMaintMessage')?.value || '').trim() || 'Maintenance Mode. Not currently available. Sorry for Inconvenience.';
    if (targetId === 'ALL' && !confirm(`${enabled ? 'Turn ON' : 'Turn OFF'} Maintenance Mode for ALL kiosks?`)) {
        return;
    }
    await applyMaintenanceMode(targetId, enabled, message);
}

async function applyMaintenanceMode(kioskId, enabled, message) {
    try {
        const res = await apiFetch('/api/admin/maintenance', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kioskId, enabled, message })
        });
        const data = await res.json();
        showToast(data.message || (enabled ? 'Maintenance Mode enabled.' : 'Maintenance Mode disabled.'));
        fetchKiosks(false);
    } catch (err) {
        showToast('Failed to update Maintenance Mode: ' + err.message);
    }
}

async function fetchUpdatePackageInfo() {
    try {
        const res = await apiFetch('/api/admin/update-package');
        currentUpdatePackage = await res.json();
        const badge = document.getElementById('lblCurrentPkgBadge');
        const infoBox = document.getElementById('pkgCurrentInfo');
        if (currentUpdatePackage && currentUpdatePackage.available) {
            const mb = (currentUpdatePackage.sizeBytes / (1024 * 1024)).toFixed(2);
            badge.textContent = `Ready: v${currentUpdatePackage.version}`;
            badge.className = 'badge badge-online';
            infoBox.innerHTML = `<strong>Active Package:</strong> ${escapeHtml(currentUpdatePackage.fileName)} &nbsp;·&nbsp; <strong>v${escapeHtml(currentUpdatePackage.version)}</strong> &nbsp;·&nbsp; ${mb} MB<br>
                <span style="color:#94a3b8;">Uploaded ${new Date(currentUpdatePackage.uploadedAt).toLocaleString()} · SHA-256: <code>${escapeHtml((currentUpdatePackage.sha256 || '').slice(0, 16))}...</code></span>
                ${currentUpdatePackage.notes ? `<div style="margin-top:4px; color:#e2e8f0;">Notes: ${escapeHtml(currentUpdatePackage.notes)}</div>` : ''}`;
        } else {
            badge.textContent = 'No Package Uploaded';
            badge.className = 'badge badge-unlocked';
            infoBox.innerHTML = 'No update package uploaded yet. Zip the contents of your <code>publish</code> folder and upload it below.';
        }
    } catch { }
}

function extractVersionFromFileName(fileName) {
    const clean = String(fileName || '').replace(/\.zip$/i, '');
    const m = clean.match(/(?:^|[^0-9])v?(\d+\.\d+(?:\.\d+){0,2})(?:[^0-9]|$)/i);
    return m ? m[1] : '';
}

function autoDetectVersionFromZip(inputEl) {
    const file = inputEl?.files?.[0];
    if (!file) return;
    const detected = extractVersionFromFileName(file.name);
    const verInput = document.getElementById('txtUploadVersion');
    if (verInput && detected) {
        verInput.value = detected;
    }
}

async function uploadUpdatePackage() {
    const fileInput = document.getElementById('fileUpdateZip');
    const file = fileInput?.files?.[0];
    if (!file) {
        return showToast('Please select a KioskBiz .zip file first.');
    }
    const verInput = document.getElementById('txtUploadVersion');
    const detectedVer = extractVersionFromFileName(file.name);
    const version = (verInput?.value || '').trim() || detectedVer || 'custom';
    if (verInput && !verInput.value.trim() && detectedVer) {
        verInput.value = detectedVer;
    }
    const notes = (document.getElementById('txtUploadNotes')?.value || '').trim();
    const btn = document.getElementById('btnUploadUpdateZip');

    btn.disabled = true;
    btn.textContent = 'Uploading...';
    try {
        const res = await apiFetch('/api/admin/update-package', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/zip',
                'X-Update-Version': encodeURIComponent(version),
                'X-File-Name': encodeURIComponent(file.name),
                'X-Update-Notes': encodeURIComponent(notes)
            },
            body: file
        });
        const data = await res.json();
        if (res.ok && data.success) {
            fileInput.value = '';
            showToast(`Uploaded update package v${version} successfully!`);
            await fetchUpdatePackageInfo();
            renderUpdatesTable();
        } else {
            showToast('Upload failed: ' + (data.error || 'Unknown error'));
        }
    } catch (err) {
        showToast('Upload error: ' + err.message);
    } finally {
        btn.disabled = false;
        btn.textContent = '⬆ Upload Update Package to Portal';
    }
}

async function pushAppUpdate(kioskId) {
    if (!currentUpdatePackage || !currentUpdatePackage.available) {
        await fetchUpdatePackageInfo();
        if (!currentUpdatePackage || !currentUpdatePackage.available) {
            return showToast('Upload a KioskBiz .zip update package in the Updates & Maint. tab first.');
        }
    }
    const targetLabel = kioskId === 'ALL' ? 'ALL registered kiosks' : 'this kiosk';
    if (!confirm(`Push KioskBiz v${currentUpdatePackage.version} to ${targetLabel}?\n\nEach kiosk will show Maintenance Mode, download the update, swap files, and restart automatically.`)) {
        return;
    }

    try {
        const res = await apiFetch(`/api/admin/kiosks/${encodeURIComponent(kioskId)}/push-update`, { method: 'POST' });
        const data = await res.json();
        showToast(data.message || 'Update command sent.');
        fetchKiosks(false);
    } catch (err) {
        showToast('Push update failed: ' + err.message);
    }
}

function renderUpdatesTable() {
    const sel = document.getElementById('selMaintTarget');
    if (sel) {
        const prev = sel.value || 'ALL';
        sel.innerHTML = '<option value="ALL">ALL Kiosks</option>' +
            kiosksData.map(k => `<option value="${escapeHtml(k.kioskId)}" ${k.kioskId === prev ? 'selected' : ''}>${escapeHtml(k.displayName)}</option>`).join('');
    }

    const tbody = document.getElementById('updatesTableBody');
    if (!tbody) return;
    if (!kiosksData.length) {
        tbody.innerHTML = '<tr><td colspan="6" style="text-align:center; padding:24px; color:#94a3b8;">No kiosks registered yet.</td></tr>';
        return;
    }

    tbody.innerHTML = kiosksData.map(k => {
        const statusBadge = !k.isOnline
            ? '<span class="badge badge-offline">● Offline</span>'
            : k.maintenanceModeEnabled
                ? '<span class="badge badge-locked">● Maintenance</span>'
                : '<span class="badge badge-online">● Online</span>';
        const maintBadge = k.maintenanceModeEnabled
            ? '<span class="badge badge-locked">ON</span>'
            : '<span class="badge badge-unlocked">OFF</span>';
        const intervalMins = k.syncIntervalMinutes || 30;
        let connHint = '';
        if (k.instantLiveReady) {
            connHint = '<div class="kiosk-meta" style="color:#34d399;">⚡ Live SSE Ready (Immediate)</div>';
        } else if (k.lastSeen) {
            const elapsedMins = Math.floor((Date.now() - Date.parse(k.lastSeen)) / 60000);
            const remainMins = Math.max(0, intervalMins - elapsedMins);
            connHint = remainMins > 0
                ? `<div class="kiosk-meta" style="color:#fbbf24;">Next check-in in ~${remainMins}m (every ${intervalMins}m)</div>`
                : `<div class="kiosk-meta" style="color:#fbbf24;">Check-in due any moment</div>`;
        }

        const updStatus = k.lastUpdateMessage
            ? `<div style="font-size:12px;">${escapeHtml(k.lastUpdateMessage)}</div><div class="kiosk-meta">${formatTimeAgo(k.lastUpdateAt)}</div>`
            : '<span style="color:#64748b;">—</span>';

        return `<tr>
            <td>
                <div class="kiosk-name">${escapeHtml(k.displayName)}</div>
                <div class="kiosk-meta">${escapeHtml(k.machineName)} · ${escapeHtml(k.loggedInUser || '')}</div>
                ${connHint}
            </td>
            <td>${statusBadge}</td>
            <td><code>v${escapeHtml(k.version || '?')}</code></td>
            <td>${maintBadge}</td>
            <td>${updStatus}</td>
            <td>
                <div class="actions-cell">
                    <button class="btn btn-green btn-sm" onclick="pushAppUpdate('${escapeHtml(k.kioskId)}')">🚀 Push Update</button>
                    <button class="btn ${k.maintenanceModeEnabled ? 'btn-outline' : 'btn-amber'} btn-sm" onclick="toggleKioskMaintenance('${escapeHtml(k.kioskId)}')">${k.maintenanceModeEnabled ? 'Exit Maint.' : 'Maint. ON'}</button>
                </div>
            </td>
        </tr>`;
    }).join('');
}

// ---------- Remote Commands & Config ----------

async function sendCommand(kioskId, action, value = null, skipConfirm = false) {
    const labels = {
        reset_session: 'Reset Guest Session',
        show_screensaver: 'Activate Screensaver',
        restart_app: 'Reboot APP (KioskBiz)',
        restart_pc: 'Restart CPU (Windows Computer)',
        navigate: `Navigate to ${value}`
    };
    const label = labels[action] || action;
    if (!skipConfirm && !confirm(`Send "${label}" to ${kioskId === 'ALL' ? 'ALL kiosks' : 'this kiosk'}?`)) {
        return;
    }

    try {
        const res = await apiFetch('/api/admin/command', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kioskId, action, value })
        });
        const data = await res.json();
        showToast(data.message || 'Command queued.');
    } catch (err) {
        showToast('Command failed: ' + err.message);
    }
}

function sendGlobalCommand(action) {
    sendCommand('ALL', action);
}

async function deleteKiosk(kioskId) {
    if (!confirm('Remove this offline kiosk from the monitoring list?')) return;
    try {
        await apiFetch(`/api/admin/kiosks/${encodeURIComponent(kioskId)}`, { method: 'DELETE' });
        showToast('Kiosk removed.');
        fetchKiosks();
    } catch (err) {
        showToast('Failed to remove kiosk: ' + err.message);
    }
}

let cfgAppsDraft = [];

function switchConfigTab(tabName) {
    document.querySelectorAll('.cfg-tab').forEach(btn => {
        btn.classList.toggle('active', btn.dataset.cfgtab === tabName);
    });
    ['general', 'security', 'printer', 'filter', 'apps'].forEach(name => {
        const el = document.getElementById(`cfgtab-${name}`);
        if (el) el.classList.toggle('hidden', name !== tabName);
    });
}

function renderConfigAppsList() {
    const wrap = document.getElementById('cfgAppsList');
    if (!cfgAppsDraft.length) {
        wrap.innerHTML = '<div class="cfg-box" style="text-align:center; color:#94a3b8;">No applications configured yet. Add one below or click Auto-Detect.</div>';
        return;
    }

    const categories = ['Office & Documents', 'Games', 'Utilities', 'Web', 'General'];
    wrap.innerHTML = cfgAppsDraft.map((app, idx) => {
        const curCat = app.category || app.Category || 'General';
        const catList = categories.includes(curCat) ? categories : [...categories, curCat];
        const catOptions = catList.map(c => `<option value="${escapeHtml(c)}" ${c === curCat ? 'selected' : ''}>${escapeHtml(c)}</option>`).join('');
        const enabled = (app.isEnabled ?? app.IsEnabled) !== false;
        const name = app.name ?? app.Name ?? '';
        const exePath = app.executablePath ?? app.ExecutablePath ?? '';

        return `<div class="cfg-app-row">
            <input type="checkbox" ${enabled ? 'checked' : ''} onchange="cfgAppsDraft[${idx}].isEnabled = this.checked" title="Enable / Disable app">
            <input type="text" value="${escapeHtml(name)}" oninput="cfgAppsDraft[${idx}].name = this.value" placeholder="App Name">
            <input type="text" value="${escapeHtml(exePath)}" oninput="cfgAppsDraft[${idx}].executablePath = this.value" placeholder="Path or URL">
            <select onchange="cfgAppsDraft[${idx}].category = this.value">${catOptions}</select>
            <button type="button" class="btn btn-red btn-sm" onclick="removeConfigAppRow(${idx})" title="Remove">✕</button>
        </div>`;
    }).join('');
}

function addConfigAppRow() {
    const nameEl = document.getElementById('cfgNewAppName');
    const pathEl = document.getElementById('cfgNewAppPath');
    const catEl = document.getElementById('cfgNewAppCategory');
    const name = nameEl.value.trim();
    const executablePath = pathEl.value.trim();
    const category = catEl.value || 'General';

    if (!name || !executablePath) {
        return showToast('Enter both an Application Name and Executable Path / URL.');
    }

    cfgAppsDraft.push({
        id: (crypto?.randomUUID ? crypto.randomUUID() : `app-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`),
        name,
        executablePath,
        arguments: '',
        iconPath: '',
        category,
        isEnabled: true
    });
    nameEl.value = '';
    pathEl.value = '';
    renderConfigAppsList();
}

function removeConfigAppRow(idx) {
    cfgAppsDraft.splice(idx, 1);
    renderConfigAppsList();
}

async function triggerRemoteAutoDetectApps() {
    const kioskId = document.getElementById('cfgKioskId').value;
    if (!kioskId) return;
    try {
        showToast('Asking kiosk to auto-detect installed applications...');
        await apiFetch('/api/admin/command', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kioskId, action: 'auto_detect_apps' })
        });
        setTimeout(async () => {
            await fetchKiosks(false);
            const k = kiosksData.find(x => x.kioskId === kioskId);
            if (k && Array.isArray(k.allowedApps)) {
                cfgAppsDraft = k.allowedApps.map(a => ({
                    id: a.id || a.Id || '',
                    name: a.name || a.Name || '',
                    executablePath: a.executablePath || a.ExecutablePath || '',
                    arguments: a.arguments || a.Arguments || '',
                    iconPath: a.iconPath || a.IconPath || '',
                    category: a.category || a.Category || 'General',
                    isEnabled: (a.isEnabled ?? a.IsEnabled) !== false
                }));
                renderConfigAppsList();
                showToast('Installed applications refreshed from kiosk!');
            }
        }, 3200);
    } catch (err) {
        showToast('Auto-detect request failed: ' + err.message);
    }
}

function openConfigModal(kioskId) {
    const k = kiosksData.find(x => x.kioskId === kioskId);
    if (!k) return;

    switchConfigTab('general');
    document.getElementById('cfgKioskId').value = kioskId;
    document.getElementById('cfgModalTitle').textContent = `Configure: ${k.displayName}`;

    // General & Branding
    document.getElementById('cfgDisplayName').value = k.displayName || '';
    document.getElementById('cfgHotelName').value = k.hotelName || '';
    document.getElementById('cfgLogoPath').value = k.logoImagePath || 'Assets/hotel_logo.png';
    document.getElementById('cfgHomePageUrl').value = k.homePageUrl || 'https://www.google.ca';
    document.getElementById('cfgSyncInterval').value = k.syncIntervalMinutes || 30;
    document.getElementById('cfgIdleTimeout').value = k.idleTimeoutSeconds || 240;
    document.getElementById('cfgEnableScreensaver').checked = k.enableScreenSaver !== false;
    document.getElementById('cfgAllowLiveView').checked = k.allowRemoteLiveView !== false;
    document.getElementById('cfgAdminPassword').value = '';

    // Security & Lockdown
    document.getElementById('cfgLockdown').checked = !!k.lockdownEnabled;
    document.getElementById('cfgBlockDownloads').checked = k.blockBrowserDownloads !== false;
    document.getElementById('cfgAutoResetDownloads').checked = k.autoResetDownloads !== false;
    document.getElementById('cfgBlockDriveAccess').checked = k.blockDriveAccess !== false;
    document.getElementById('cfgBlockUsbStorage').checked = !!k.blockUsbStorage;
    const usbHelp = document.getElementById('cfgUsbHelp');
    if (usbHelp) {
        usbHelp.textContent = k.isAdminSession
            ? 'This kiosk is currently running with Administrator privileges — USB storage blocking can be toggled immediately.'
            : 'Blocks USB storage drives while keeping keyboards, mice, and printers working. Note: Currently signed in as a standard user (' + (k.loggedInUser || 'KioskUser') + '), so toggling USBSTOR requires running KioskBiz as Administrator once.';
    }

    // Printer
    const printerSel = document.getElementById('cfgPrinterSelect');
    const installed = Array.isArray(k.installedPrinters) ? k.installedPrinters : [];
    const curPrinter = k.designatedPrinterName || '';
    const printerNames = [...installed];
    if (curPrinter && !printerNames.includes(curPrinter)) {
        printerNames.push(curPrinter);
    }
    printerSel.innerHTML = '<option value="">(Use Windows System Default Printer)</option>' +
        printerNames.map(p => `<option value="${escapeHtml(p)}" ${p === curPrinter ? 'selected' : ''}>${escapeHtml(p)}</option>`).join('');
    document.getElementById('cfgPrinterCustom').value = '';
    document.getElementById('cfgShowPrintDialog').checked = k.showPrintDialog !== false;
    const printerHelp = document.getElementById('cfgPrinterHelp');
    if (printerHelp) {
        printerHelp.textContent = installed.length
            ? `${installed.length} printer(s) detected on ${k.machineName || 'this kiosk'}.`
            : 'No printers reported yet (the kiosk will report installed printers automatically on its next check-in after updating to v2.3+).';
    }

    // Web Filtering
    document.getElementById('cfgFilterEnabled').checked = k.filterEnabled !== false;
    document.getElementById('cfgBlockAdult').checked = k.blockAdultContent !== false;
    const domains = Array.isArray(k.blockedDomains) ? k.blockedDomains : [];
    const keywords = Array.isArray(k.blockedKeywords) ? k.blockedKeywords : [];
    document.getElementById('cfgBlockedDomains').value = domains.join('\n');
    document.getElementById('cfgBlockedKeywords').value = keywords.join('\n');

    // Allowed Apps
    const rawApps = Array.isArray(k.allowedApps) ? k.allowedApps : [];
    cfgAppsDraft = rawApps.map(a => ({
        id: a.id || a.Id || '',
        name: a.name || a.Name || '',
        executablePath: a.executablePath || a.ExecutablePath || '',
        arguments: a.arguments || a.Arguments || '',
        iconPath: a.iconPath || a.IconPath || '',
        category: a.category || a.Category || 'General',
        isEnabled: (a.isEnabled ?? a.IsEnabled) !== false
    }));
    renderConfigAppsList();

    document.getElementById('configModal').classList.remove('hidden');
}

function closeConfigModal() {
    document.getElementById('configModal').classList.add('hidden');
}

function parseLinesList(text) {
    return (text || '')
        .split(/\r?\n|,/)
        .map(s => s.trim().toLowerCase())
        .filter(Boolean)
        .filter((v, i, arr) => arr.indexOf(v) === i);
}

async function submitConfigUpdate(pushToAll = false) {
    const targetId = pushToAll ? 'ALL' : document.getElementById('cfgKioskId').value;
    if (pushToAll && !confirm('Push all these settings (Branding, Security, Web Filtering, Allowed Apps, Screensaver, Sync) to EVERY registered kiosk?\n\n(Each kiosk will keep its own Kiosk Name and Designated Printer.)')) {
        return;
    }

    const customPrinter = document.getElementById('cfgPrinterCustom').value.trim();
    const selectedPrinter = customPrinter || document.getElementById('cfgPrinterSelect').value;
    const newAdminPassword = document.getElementById('cfgAdminPassword').value.trim();

    const cleanedApps = cfgAppsDraft
        .map(a => ({
            id: a.id || '',
            name: (a.name || '').trim(),
            executablePath: (a.executablePath || '').trim(),
            arguments: a.arguments || '',
            iconPath: a.iconPath || '',
            category: (a.category || 'General').trim() || 'General',
            isEnabled: a.isEnabled !== false
        }))
        .filter(a => a.name && a.executablePath);

    const configUpdate = {
        kioskDisplayName: document.getElementById('cfgDisplayName').value.trim(),
        hotelName: document.getElementById('cfgHotelName').value.trim(),
        logoImagePath: document.getElementById('cfgLogoPath').value.trim(),
        homePageUrl: document.getElementById('cfgHomePageUrl').value.trim(),
        syncIntervalMinutes: Math.max(1, Math.min(1440, parseInt(document.getElementById('cfgSyncInterval').value, 10) || 30)),
        allowRemoteLiveView: document.getElementById('cfgAllowLiveView').checked,
        idleTimeoutSeconds: Math.max(15, parseInt(document.getElementById('cfgIdleTimeout').value, 10) || 240),
        enableScreenSaver: document.getElementById('cfgEnableScreensaver').checked,
        lockdownModeEnabled: document.getElementById('cfgLockdown').checked,
        blockBrowserDownloads: document.getElementById('cfgBlockDownloads').checked,
        autoResetDownloads: document.getElementById('cfgAutoResetDownloads').checked,
        blockDriveAccess: document.getElementById('cfgBlockDriveAccess').checked,
        blockUsbStorage: document.getElementById('cfgBlockUsbStorage').checked,
        designatedPrinterName: selectedPrinter,
        showPrintDialog: document.getElementById('cfgShowPrintDialog').checked,
        filterEnabled: document.getElementById('cfgFilterEnabled').checked,
        blockAdultContent: document.getElementById('cfgBlockAdult').checked,
        blockedDomains: parseLinesList(document.getElementById('cfgBlockedDomains').value),
        blockedKeywords: parseLinesList(document.getElementById('cfgBlockedKeywords').value),
        allowedApps: cleanedApps
    };

    if (newAdminPassword) {
        configUpdate.adminPassword = newAdminPassword;
    }

    try {
        const res = await apiFetch('/api/admin/config', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kioskId: targetId, configUpdate })
        });
        const data = await res.json();
        closeConfigModal();
        showToast(data.message || 'Configuration queued.');
        fetchKiosks();
    } catch (err) {
        showToast('Error pushing config: ' + err.message);
    }
}

// ---------- Usage History & Analytics ----------

let usageSearchDebounce = null;
function debouncedFetchUsage() {
    clearTimeout(usageSearchDebounce);
    usageSearchDebounce = setTimeout(() => fetchUsageHistory(), 280);
}

function populateUsageKioskDropdown() {
    const sel = document.getElementById('selUsageKiosk');
    if (!sel) return;
    const prev = sel.value || 'ALL';
    sel.innerHTML = '<option value="ALL">All Kiosks</option>' +
        kiosksData.map(k => `<option value="${escapeHtml(k.kioskId)}" ${k.kioskId === prev ? 'selected' : ''}>${escapeHtml(k.displayName)}</option>`).join('');
}

function formatDurationShort(sec) {
    if (!sec || sec <= 0) return '—';
    const m = Math.floor(sec / 60);
    const s = sec % 60;
    return m > 0 ? `${m}m ${s}s` : `${s}s`;
}

function getUsageQueryParams() {
    const params = new URLSearchParams();
    const kioskId = document.getElementById('selUsageKiosk')?.value || 'ALL';
    const days = document.getElementById('selUsageDays')?.value || '7';
    const type = document.getElementById('selUsageType')?.value || 'all';
    const q = (document.getElementById('txtUsageSearch')?.value || '').trim();
    if (kioskId && kioskId !== 'ALL') params.set('kioskId', kioskId);
    if (days && days !== '0') params.set('days', days);
    if (type && type !== 'all') params.set('type', type);
    if (q) params.set('q', q);
    return params.toString();
}

async function syncAndFetchUsage() {
    try {
        showToast('Requesting latest buffered usage logs from online kiosks...');
        await apiFetch('/api/admin/usage/flush', { method: 'POST' });
        setTimeout(() => fetchUsageHistory(true), 1200);
    } catch (err) {
        fetchUsageHistory(false);
    }
}

async function fetchUsageHistory(showNotice = false) {
    try {
        populateUsageKioskDropdown();
        const qs = getUsageQueryParams();
        const res = await apiFetch('/api/admin/usage' + (qs ? `?${qs}` : ''));
        const data = await res.json();
        const s = data.summary || {};
        const logs = Array.isArray(data.logs) ? data.logs : [];

        document.getElementById('uKpiSessions').textContent = s.totalSessions || 0;
        document.getElementById('uKpiAvgDur').textContent = s.avgSessionSeconds > 0
            ? `Avg session: ${formatDurationShort(s.avgSessionSeconds)}`
            : 'Avg duration: —';
        document.getElementById('uKpiVisits').textContent = s.totalSiteVisits || 0;
        document.getElementById('uKpiAppsPrints').textContent = `${s.totalAppLaunches || 0} / ${s.totalPrints || 0}`;
        document.getElementById('uKpiBlocked').textContent = s.totalBlocked || 0;

        // Top Domains bar chart
        const topWrap = document.getElementById('uTopDomains');
        const topDomains = Array.isArray(s.topDomains) ? s.topDomains : [];
        if (!topDomains.length) {
            topWrap.innerHTML = '<div style="color:#94a3b8; font-size:13px;">No website visits recorded in this period.</div>';
        } else {
            const maxCnt = Math.max(1, topDomains[0].count);
            topWrap.innerHTML = topDomains.map(d => {
                const pct = Math.max(6, Math.round((d.count / maxCnt) * 100));
                return `<div class="domain-bar-row">
                    <span class="domain-bar-label" title="${escapeHtml(d.domain)}">${escapeHtml(d.domain)}</span>
                    <div class="domain-bar-track"><div class="domain-bar-fill" style="width:${pct}%;"></div></div>
                    <span class="domain-bar-count">${d.count}</span>
                </div>`;
            }).join('');
        }

        // Breakdown by Kiosk
        const byKioskBody = document.getElementById('uByKioskBody');
        const byKiosk = Array.isArray(s.byKiosk) ? s.byKiosk : [];
        if (!byKiosk.length) {
            byKioskBody.innerHTML = '<tr><td colspan="6" style="text-align:center; padding:20px; color:#94a3b8;">No usage data in this period.</td></tr>';
        } else {
            byKioskBody.innerHTML = byKiosk.map(row => `<tr>
                <td><strong>${escapeHtml(row.kioskName)}</strong></td>
                <td>${row.sessions}</td>
                <td>${row.visits}</td>
                <td>${row.apps}</td>
                <td>${row.prints}</td>
                <td>${row.blocked > 0 ? `<span style="color:#f87171; font-weight:700;">${row.blocked}</span>` : '0'}</td>
            </tr>`).join('');
        }

        // Chronological Log Table
        const tbody = document.getElementById('usageTableBody');
        if (!logs.length) {
            tbody.innerHTML = '<tr><td colspan="5" style="text-align:center; padding:28px; color:#94a3b8;">No matching usage history yet.</td></tr>';
        } else {
            const badgeMap = {
                session_start: { label: 'SESSION START', cls: 'badge-online' },
                session_end: { label: 'SESSION END', cls: 'badge-unlocked' },
                site_visit: { label: 'WEBSITE', cls: 'badge-info' },
                app_launch: { label: 'APP LAUNCH', cls: 'badge-idle' },
                print: { label: 'PRINT', cls: 'badge-locked' },
                site_blocked: { label: 'SITE BLOCKED', cls: 'badge-offline' },
                download_blocked: { label: 'DL BLOCKED', cls: 'badge-offline' }
            };

            tbody.innerHTML = logs.map(ev => {
                const meta = badgeMap[ev.type] || { label: (ev.type || '').toUpperCase(), cls: 'badge-unlocked' };
                const durSuffix = ev.type === 'session_end' && ev.durationSeconds > 0
                    ? ` · <strong>${formatDurationShort(ev.durationSeconds)}</strong>`
                    : '';
                const detailHtml = (ev.type === 'site_visit' && /^https?:\/\//i.test(ev.detail || ''))
                    ? `<a href="${escapeHtml(ev.detail)}" target="_blank" style="color:#60a5fa; text-decoration:none;">${escapeHtml(ev.detail)}</a>`
                    : `${escapeHtml(ev.detail || '—')}${durSuffix}`;

                return `<tr>
                    <td style="white-space:nowrap; color:#94a3b8; font-size:12px;">${new Date(ev.timestamp).toLocaleString()}</td>
                    <td><strong>${escapeHtml(ev.kioskName)}</strong></td>
                    <td><span class="badge ${meta.cls}">${meta.label}</span></td>
                    <td style="color:#cbd5e1;">${escapeHtml(ev.domain || '—')}</td>
                    <td style="max-width:440px; word-break:break-word;">${detailHtml}</td>
                </tr>`;
            }).join('');
        }

        if (showNotice) showToast('Usage history synced and refreshed.');
    } catch (err) {
        console.error('Error loading usage history:', err);
    }
}

function exportUsageCsv() {
    const qs = getUsageQueryParams();
    window.location.href = '/api/admin/usage/export' + (qs ? `?${qs}` : '');
}

async function clearUsageHistory() {
    if (!confirm('Clear ALL stored usage history logs on the portal? This cannot be undone.')) return;
    try {
        await apiFetch('/api/admin/usage', { method: 'DELETE' });
        showToast('Usage history cleared.');
        fetchUsageHistory();
    } catch (err) {
        showToast('Failed to clear history: ' + err.message);
    }
}

// ---------- Activity Events ----------

async function fetchEvents() {
    try {
        const res = await apiFetch('/api/admin/events');
        const list = await res.json();
        const tbody = document.getElementById('eventsTableBody');
        if (!list.length) {
            tbody.innerHTML = '<tr><td colspan="4" style="text-align:center; padding:24px; color:#94a3b8;">No events recorded yet.</td></tr>';
            return;
        }
        tbody.innerHTML = list.map(ev => {
            const cls = ev.type === 'online' ? 'badge-online'
                : ev.type === 'offline' ? 'badge-offline'
                : ev.type === 'command' ? 'badge-locked'
                : 'badge-idle';
            return `<tr>
                <td style="white-space:nowrap; color:#94a3b8;">${new Date(ev.timestamp).toLocaleString()}</td>
                <td><span class="badge ${cls}">${escapeHtml(ev.type.toUpperCase())}</span></td>
                <td><strong>${escapeHtml(ev.kioskName)}</strong></td>
                <td>${escapeHtml(ev.message)}</td>
            </tr>`;
        }).join('');
    } catch { }
}

// ---------- Portal Setup & Settings ----------

async function fetchSettings() {
    try {
        const res = await apiFetch('/api/admin/settings');
        const data = await res.json();
        document.getElementById('txtPortalUrlReadonly').value = window.location.origin;
        document.getElementById('txtApiKeyReadonly').value = data.kioskApiKey || '';
        document.getElementById('setAdminUser').value = data.adminUsername || 'admin';
        document.getElementById('setApiKey').value = data.kioskApiKey || '';
        if (data.defaultSyncIntervalMinutes) {
            document.getElementById('txtGlobalIntervalMins').value = data.defaultSyncIntervalMinutes;
        }
        if (typeof data.dashboardRefreshSeconds === 'number') {
            setPortalRefreshDropdown(data.dashboardRefreshSeconds, true);
        }
    } catch { }
}

function copyField(id) {
    const input = document.getElementById(id);
    navigator.clipboard?.writeText(input.value).then(() => showToast('Copied to clipboard!')).catch(() => {
        input.select();
        document.execCommand('copy');
        showToast('Copied to clipboard!');
    });
}

function generateRandomKey() {
    const chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789';
    let out = 'kb-';
    for (let i = 0; i < 24; i++) out += chars[Math.floor(Math.random() * chars.length)];
    document.getElementById('setApiKey').value = out;
}

document.getElementById('portalSettingsForm').addEventListener('submit', async (e) => {
    e.preventDefault();
    const fb = document.getElementById('settingsFeedback');
    fb.className = 'hidden';

    const payload = {
        adminUsername: document.getElementById('setAdminUser').value.trim(),
        newAdminPassword: document.getElementById('setAdminPass').value,
        kioskApiKey: document.getElementById('setApiKey').value.trim()
    };

    try {
        const res = await apiFetch('/api/admin/settings', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });
        const data = await res.json();
        if (res.ok && data.success) {
            document.getElementById('setAdminPass').value = '';
            fb.className = 'alert-success';
            fb.textContent = 'Portal settings saved!';
            fetchSettings();
        } else {
            fb.className = 'alert-error';
            fb.textContent = data.error || 'Could not save settings.';
        }
    } catch (err) {
        fb.className = 'alert-error';
        fb.textContent = err.message;
    }
});

// Boot
checkAuth();
