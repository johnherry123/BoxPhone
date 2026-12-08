@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul
set SCRCPY_FOUND=
if exist "%~dp0tools\scrcpy-server.jar" set "SCRCPY_FOUND=%~dp0tools\scrcpy-server.jar"
if not defined SCRCPY_FOUND if exist "%~dp0tools\scrcpy-server" set "SCRCPY_FOUND=%~dp0tools\scrcpy-server"
if not defined SCRCPY_FOUND (
    for /f "delims=" %%S in ('where scrcpy-server 2^>nul') do if not defined SCRCPY_FOUND set "SCRCPY_FOUND=%%S"
)
if not defined SCRCPY_FOUND (
    for /d %%D in ("%LOCALAPPDATA%\Microsoft\WinGet\Packages\Genymobile.scrcpy*") do (
        if not defined SCRCPY_FOUND for /f "delims=" %%S in ('dir /b /s "%%~fD\scrcpy-server" 2^>nul') do if not defined SCRCPY_FOUND set "SCRCPY_FOUND=%%S"
    )
)
if not defined SCRCPY_FOUND (
    echo [ERROR] Thieu scrcpy-server ^(tools\scrcpy-server.jar hoac scrcpy 5.0.1^)!
    exit /b 1
)
set "BoxPhone__ScrcpyServerPath=%SCRCPY_FOUND%"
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
