# KioskBiz Fleet Monitoring Portal

Zero-dependency Node.js monitoring portal for managing all KioskBiz hotel computers with real-time **Live View**, a multi-screen **Live Wall**, remote commands, and remote configuration push.

## 1. Quick Local Testing (This Computer)

1. Double-click **`start-portal.bat`** (or run `node server.js` inside `C:\KioskBiz\AdminServer`).
2. Open your browser to: **http://localhost:5050**
3. Sign in with the default credentials:
   - **Username:** `admin`
   - **Password:** `admin123`
   *(Change this under **Connect Kiosk & Settings** before going live!)*

## 2. How Each Kiosk PC Connects

Every KioskBiz computer connects **outbound** to the portal (so you never need to open inbound ports on the kiosk PCs):

1. Open **KioskBiz** → **Admin Settings** (`Ctrl+Shift+Alt+A`).
2. Under **General & Security → Central Monitoring Portal & Live View Connection**:
   - Check **Enable Monitoring Portal Sync & Remote Management**
   - Set **Kiosk Name / Location** (e.g., `Lobby Kiosk #1`)
   - Set **Monitoring Portal URL** (e.g., `http://localhost:5050` for local testing, or `https://kiosk.yourhotel.com` on your live server)
   - Set **Portal Connection Key** (matches the key shown in the portal under **Connect Kiosk & Settings**, default: `kioskbiz-secret-2026`)
   - Check **Allow Admin Portal Live Screen View**
3. Click **Test Connection** → **Save Settings**.

## 3. Deploying to Your Live Server (Windows Server or Linux)

Copy the entire **`AdminServer`** folder to your live server (only **Node.js 18+** is required — no `npm install` needed!).

### Option A: Windows Server
- Copy `AdminServer` to e.g. `C:\KioskBizPortal\`.
- Open port `5050` (or place behind IIS/Caddy/Nginx with HTTPS).
- Run `node C:\KioskBizPortal\server.js` (or install as a Windows Service using **NSSM** or **PM2**).

### Option B: Linux Server (Ubuntu / Debian)
```bash
cd /opt/kioskbiz-portal
PORT=5050 node server.js
```
Run persistently with **PM2**:
```bash
pm2 start server.js --name kioskbiz-portal
pm2 save
pm2 startup
```
*(Recommended: put Nginx or Caddy in front of port `5050` with free Let's Encrypt HTTPS, and point your kiosks to `https://kiosk.yourdomain.com`.)*

### Optional Environment Variables
- `PORT` (default `5050`)
- `HOST` (default `0.0.0.0`)
- `ADMIN_USER` (default `admin`)
- `ADMIN_PASS` (default `admin123`)
- `KIOSK_API_KEY` (default `kioskbiz-secret-2026`)
