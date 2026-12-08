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
    echo [ERROR] Thieu scrcpy-server ^(tools\scrcpy-server.jar hoac ban cai dat scrcpy tren PATH/WinGet^)!
    echo Vui long copy file scrcpy-server.jar vao thu muc tools\ hoac cai dat scrcpy 5.0.1 truoc khi khoi dong.
    pause
    exit /b 1
)
set "BoxPhone__ScrcpyServerPath=%SCRCPY_FOUND%"
title BoxPhone Studio Server (http://localhost:5215)
cd /d "%~dp0src\BoxPhone.Server"

if /I "%~1"=="--production" (
    set ASPNETCORE_ENVIRONMENT=Production
) else if not defined ASPNETCORE_ENVIRONMENT (
    if defined BOXPHONE_ENVIRONMENT (
        set ASPNETCORE_ENVIRONMENT=%BOXPHONE_ENVIRONMENT%
    ) else (
        set ASPNETCORE_ENVIRONMENT=Development
    )
)
set ASPNETCORE_URLS=http://localhost:5215;http://localhost:5000;http://127.0.0.1:5216
set SERVER_EXE=%~dp0src\BoxPhone.Server\bin\Release\net10.0\BoxPhone.Server.exe

echo [1/3] Dang dong phien BoxPhone.Server cu (graceful shutdown toi da 12s de RadioRestoreService hoan tat)...
tasklist /FI "IMAGENAME eq BoxPhone.Server.exe" 2>nul | find /I "BoxPhone.Server.exe" >nul
if %errorlevel% equ 0 (
    taskkill /IM BoxPhone.Server.exe >nul 2>&1
    for /L %%W in (1,1,12) do (
        timeout /t 1 /nobreak >nul
        tasklist /FI "IMAGENAME eq BoxPhone.Server.exe" 2>nul | find /I "BoxPhone.Server.exe" >nul
        if errorlevel 1 goto :old_stopped
    )
    echo [WARN] Qua 12s van con tien trinh cu — buoc ket thuc de giai phong cong.
    taskkill /F /IM BoxPhone.Server.exe >nul 2>&1
    timeout /t 1 /nobreak >nul
)
:old_stopped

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
echo   Gioi han tu khoi dong lai khi crash: 5 lan
echo ===============================================================
start "" "http://localhost:5215"

set /a RESTARTS=0
set /a MAX_RESTARTS=5
:loop
"%SERVER_EXE%" --environment %ASPNETCORE_ENVIRONMENT% --contentRoot "%~dp0src\BoxPhone.Server"
set EXIT_CODE=%errorlevel%
if %EXIT_CODE% equ 0 (
    echo [INFO] Server da tat an toan ^(exit code 0^).
    goto :done
)
set /a RESTARTS+=1
if %RESTARTS% geq %MAX_RESTARTS% (
    echo [ERROR] Server dung dot ngot ^(exit code %EXIT_CODE%^) qua %MAX_RESTARTS% lan lien tiep. Dung tu khoi dong lai!
    pause
    exit /b %EXIT_CODE%
)
echo [WARN] Server dung voi ma loi %EXIT_CODE%. Thu khoi dong lai ^(%RESTARTS%/%MAX_RESTARTS%^) sau 3 giay...
timeout /t 3 /nobreak >nul
goto loop

:done
endlocal
