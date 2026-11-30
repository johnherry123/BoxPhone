@echo off
chcp 65001 >nul
if not exist "%~dp0tools\scrcpy-server.jar" (
    echo [ERROR] Thieu tools\scrcpy-server.jar ^(ban scrcpy 5.0.1 da patch scrdsp^)!
    echo Vui long copy dung file scrcpy-server.jar vao thu muc tools\ truoc khi khoi dong.
    pause
    exit /b 1
)
title BoxPhone Studio Server (http://localhost:5215)
cd /d "%~dp0src\BoxPhone.Server"
if not defined ASPNETCORE_ENVIRONMENT set ASPNETCORE_ENVIRONMENT=Development
set ASPNETCORE_URLS=http://localhost:5215;http://localhost:5000;http://127.0.0.1:5216
set SERVER_EXE=%~dp0src\BoxPhone.Server\bin\Release\net10.0\BoxPhone.Server.exe

echo [1/3] Dang dong phien BoxPhone.Server cu (neu dang chay ngam) de tranh xung dot cong 5215/10801...
taskkill /IM BoxPhone.Server.exe >nul 2>&1
timeout /t 2 /nobreak >nul
tasklist /FI "IMAGENAME eq BoxPhone.Server.exe" 2>nul | find /I "BoxPhone.Server.exe" >nul && taskkill /F /IM BoxPhone.Server.exe >nul 2>&1
timeout /t 1 /nobreak >nul

where dotnet >nul 2>&1
if %errorlevel% equ 0 (
    echo [2/3] Dang dong bo ban build Release moi nhat...
    dotnet build "%~dp0src\BoxPhone.Server\BoxPhone.Server.csproj" -c Release --nologo -v q
    if errorlevel 1 (
        echo Build that bai!
        pause
        exit /b 1
    )
) else if not exist "%SERVER_EXE%" (
    echo Khong tim thay BoxPhone.Server.exe va chua cai .NET SDK!
    pause
    exit /b 1
)

echo [3/3] Khoi dong ket noi USB ADB...
for /f "delims=" %%A in ('where adb 2^>nul') do (
    "%%A" start-server >nul 2>&1
    "%%A" reconnect offline >nul 2>&1
    goto :adb_done
)
for /f "delims=" %%A in ('dir /b /s "%LOCALAPPDATA%\Microsoft\WinGet\Packages\adb.exe" 2^>nul') do (
    "%%A" start-server >nul 2>&1
    "%%A" reconnect offline >nul 2>&1
    goto :adb_done
)
:adb_done

echo ===============================================================
echo   BoxPhone Studio Server dang chay tai: http://localhost:5215
echo   Che do: %ASPNETCORE_ENVIRONMENT%
echo ===============================================================
start "" "http://localhost:5215"
:loop
"%SERVER_EXE%" --environment %ASPNETCORE_ENVIRONMENT% --contentRoot "%~dp0src\BoxPhone.Server"
timeout /t 2 >nul
goto loop
