@echo off
chcp 65001 >nul
title BoxPhone Studio Server (http://localhost:5215)
cd /d "%~dp0src\BoxPhone.Server"
set ASPNETCORE_ENVIRONMENT=Development
set ASPNETCORE_URLS=http://localhost:5215;http://localhost:5000;http://127.0.0.1:5216
echo ===============================================================
echo   BoxPhone Studio Server dang chay tai: http://localhost:5215
echo ===============================================================
start "" "http://localhost:5215"
:loop
"%~dp0src\BoxPhone.Server\bin\Release\net10.0\BoxPhone.Server.exe" --contentRoot "%~dp0src\BoxPhone.Server"
timeout /t 2 >nul
goto loop
