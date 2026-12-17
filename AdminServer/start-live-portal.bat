@echo off
title Start KioskBiz Live Portal & ngrok
cd /d "%~dp0"

echo ========================================================
echo   Starting KioskBiz Monitoring Portal (Port 5055)...
echo ========================================================
call pm2 delete kioskbiz-portal >nul 2>&1
call pm2 start ecosystem.config.js

if exist "%~dp0..\ngrok.exe" (
    if exist "%~dp0..\ngrok.yml" (
        echo.
        echo ========================================================
        echo   Starting ngrok Tunnel...
        echo ========================================================
        call pm2 delete kioskbiz-ngrok >nul 2>&1
        call pm2 start "%~dp0..\ngrok.exe" --interpreter none --name kioskbiz-ngrok -- start --config "%~dp0..\ngrok.yml" kioskbiz
    ) else (
        echo [WARNING] ngrok.yml not found in parent folder. Skipping ngrok.
    )
) else (
    echo [WARNING] ngrok.exe not found in parent folder. Skipping ngrok.
)

call pm2 save
echo.
call pm2 status
echo.
echo Portal Local URL : http://localhost:5055
echo You can now close this window; services will keep running in the background.
pause
