@echo off
title KioskBiz Fleet Monitoring Portal (Port 5055)
cd /d "%~dp0"
set PORT=5055
echo Starting KioskBiz Fleet Monitoring Portal on http://localhost:5055 ...
node server.js
pause
