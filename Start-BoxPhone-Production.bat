@echo off
setlocal
chcp 65001 >nul
if not exist "%~dp0tools\scrcpy-server.jar" (
    echo [ERROR] Thieu tools\scrcpy-server.jar!
    exit /b 1
)
if not exist "%~dp0src\BoxPhone.Server\appsettings.Production.json" (
    if not defined Jwt__Key (
        echo [ERROR] Production yeu cau src\BoxPhone.Server\appsettings.Production.json hoac bien moi truong Jwt__Key / Auth__ApiKey!
        echo Tham khao src\BoxPhone.Server\appsettings.Production.example.json.
        exit /b 1
    )
)
title BoxPhone Studio Server [PRODUCTION]
set ASPNETCORE_ENVIRONMENT=Production
cd /d "%~dp0src\BoxPhone.Server"
set SERVER_EXE=%~dp0src\BoxPhone.Server\bin\Release\net10.0\BoxPhone.Server.exe
if not exist "%SERVER_EXE%" (
    dotnet build "%~dp0src\BoxPhone.Server\BoxPhone.Server.csproj" -c Release --nologo
    if errorlevel 1 exit /b 1
)
"%SERVER_EXE%" --environment Production --contentRoot "%~dp0src\BoxPhone.Server"
exit /b %errorlevel%
