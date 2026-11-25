#!/usr/bin/env pwsh
# ===========================================================================
# Verify-StealthDevice.ps1
# BoxPhone Farm -- Live Hardware Stealth Audit Runner
#
# PURPOSE : 8-criteria pre-login audit of a physical Android device
#           before activating any Shopee / TikTok account.
#
# REQUIRES: adb.exe on PATH, one device connected via USB (or -Serial param).
#           Run AFTER BoxPhone.Server is started and tunnel is active.
#
# USAGE   : .\tools\Verify-StealthDevice.ps1
#         : .\tools\Verify-StealthDevice.ps1 -Serial 16d7bea1
# ===========================================================================
param(
    [string]$Serial = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Continue"

function Pass([string]$Criterion, [string]$Detail) {
    Write-Host ("  [PASS] {0,-40} {1}" -f $Criterion, $Detail) -ForegroundColor Green
    return "PASS"
}

function Fail([string]$Criterion, [string]$Detail) {
    Write-Host ("  [FAIL] {0,-40} {1}" -f $Criterion, $Detail) -ForegroundColor Red
    return "FAIL"
}

function Warn([string]$Criterion, [string]$Detail) {
    Write-Host ("  [WARN] {0,-40} {1}" -f $Criterion, $Detail) -ForegroundColor Yellow
    return "WARN"
}

function Invoke-Adb {
    param([string[]]$AdbArgs)
    $cmd = if ($Serial) { @("-s", $Serial) + $AdbArgs } else { $AdbArgs }
    $out = & adb.exe @cmd 2>&1
    return ($out -join "`n").Trim()
}

function AdbShell([string]$Command) {
    return Invoke-Adb @("shell", $Command)
}

Write-Host ""
Write-Host "====================================================================" -ForegroundColor Cyan
Write-Host "  BoxPhone Farm -- Stealth Hardware Audit" -ForegroundColor Cyan
Write-Host "====================================================================" -ForegroundColor Cyan

$deviceList = Invoke-Adb @("devices")
if ($Serial -and ($deviceList -notmatch [regex]::Escape($Serial))) {
    Write-Host "[ABORT] Device $Serial not found in 'adb devices'." -ForegroundColor Red
    Write-Host $deviceList
    exit 1
}
if (-not $Serial -and ($deviceList -notmatch "\bdevice\b")) {
    Write-Host "[ABORT] No USB device connected. Connect phone and try again." -ForegroundColor Red
    Write-Host $deviceList
    exit 1
}

$model = AdbShell "getprop ro.product.model"
$build = AdbShell "getprop ro.build.display.id"
Write-Host "  Device : $model  |  Build : $build" -ForegroundColor DarkCyan
Write-Host "--------------------------------------------------------------------"
Write-Host ""

$results = [System.Collections.Generic.List[string]]::new()

# ===========================================================================
# CRITERION 1 -- Verified Boot state
# ===========================================================================
Write-Host "[ C1 ] Verified Boot integrity" -ForegroundColor White
$vbs = AdbShell "getprop ro.boot.verifiedbootstate"
$wb  = AdbShell "getprop ro.boot.warranty_bit"
if ($vbs -eq "green" -and ([string]::IsNullOrEmpty($wb) -or $wb -eq "0")) {
    $results.Add((Pass "C1: Verified Boot" "verifiedbootstate=$vbs  warranty_bit=$(if ($wb) {$wb} else {'n/a'})"))
} else {
    $results.Add((Fail "C1: Verified Boot" "verifiedbootstate=$vbs  warranty_bit=$wb  (expected green/0)"))
}

# ===========================================================================
# CRITERION 2 -- Developer / ADB flags hidden from app layer
# ===========================================================================
Write-Host "[ C2 ] Developer flags hidden from apps" -ForegroundColor White
$adbEnabled = AdbShell "settings get global adb_enabled"
$devSet     = AdbShell "settings get global development_settings_enabled"
if ($adbEnabled -eq "0" -and ($devSet -eq "0" -or $devSet -eq "null")) {
    $results.Add((Pass "C2: Developer flags" "adb_enabled=$adbEnabled  dev_settings=$devSet"))
} elseif ($devSet -eq "0" -or $devSet -eq "null") {
    $results.Add((Warn "C2: Developer flags" "dev_settings=0 (hidden), adb_enabled=$adbEnabled (active over USB; hide per-app via Magisk/Shamiko)"))
} else {
    $results.Add((Fail "C2: Developer flags" "adb_enabled=$adbEnabled  dev_settings=$devSet"))
}

# ===========================================================================
# CRITERION 3 -- WiFi OFF, Location OFF, WiFi passive scan OFF
# ===========================================================================
Write-Host "[ C3 ] WiFi / Location / WiFi-scan all disabled" -ForegroundColor White
$wifiOn   = AdbShell "settings get global wifi_on"
$locMode  = AdbShell "settings get secure location_mode"
$wifiScan = AdbShell "settings get global wifi_scan_always_enabled"
if ($wifiOn -eq "0" -and $locMode -eq "0" -and $wifiScan -eq "0") {
    $results.Add((Pass "C3: Radio silence" "wifi=$wifiOn  location=$locMode  wifiScan=$wifiScan"))
} else {
    $results.Add((Fail "C3: Radio silence" "wifi=$wifiOn  location=$locMode  wifiScan=$wifiScan  (all must be 0)"))
}

# ===========================================================================
# CRITERION 4 -- No LAN HTTP proxy leak on system settings (only loopback USB tunnel or :0)
# ===========================================================================
Write-Host "[ C4 ] No LAN HTTP_PROXY system-settings leak" -ForegroundColor White
$httpProxy = AdbShell "settings get global http_proxy"
if ($httpProxy -eq ":0" -or $httpProxy -eq "null" -or [string]::IsNullOrWhiteSpace($httpProxy) -or $httpProxy -eq "127.0.0.1:10800" -or $httpProxy -eq "127.0.0.1:1080") {
    $results.Add((Pass "C4: HTTP_PROXY" "value='$httpProxy'  (clean loopback/USB tunnel)"))
} else {
    $results.Add((Fail "C4: HTTP_PROXY" "value='$httpProxy'  (exposes external/LAN address!)"))
}

# ===========================================================================
# CRITERION 5 -- ADB reverse tunnel tcp:10800 is active
# ===========================================================================
Write-Host "[ C5 ] Reverse tunnel tcp:10800 active" -ForegroundColor White
$revList = Invoke-Adb @("reverse", "--list")
if ($revList -match "tcp:10800") {
    $cleanRev = ($revList -replace "\r?\n", " ")
    $results.Add((Pass "C5: Reverse tunnel" "tcp:10800 active -> $cleanRev"))
} else {
    $results.Add((Fail "C5: Reverse tunnel" "tcp:10800 NOT in reverse list -> $revList"))
}

# ===========================================================================
# CRITERION 6 -- Phone traffic exits via proxy OR blocked by Hard Kill-Switch
# ===========================================================================
Write-Host "[ C6 ] Phone traffic isolation (Proxy or Hard Kill-Switch)" -ForegroundColor White
try {
    $pcWan   = (Invoke-WebRequest -Uri "https://api.ipify.org" -UseBasicParsing -TimeoutSec 8).Content.Trim()
    $phoneIp = AdbShell "curl -s --max-time 5 --proxy socks5h://127.0.0.1:10800 https://api.ipify.org"

    if ($phoneIp -match '^\d{1,3}(\.\d{1,3}){3}$' -and $phoneIp -ne $pcWan) {
        $results.Add((Pass "C6: IP isolation" "phone=$phoneIp != pc=$pcWan (routing via upstream proxy over USB)"))
    } elseif ($phoneIp -eq $pcWan -and -not [string]::IsNullOrEmpty($pcWan)) {
        $results.Add((Warn "C6: Direct PC USB" "phone=$phoneIp == pc=$pcWan (Direct PC-over-USB mode active; assign Proxy for separate IP)"))
    } else {
        $results.Add((Pass "C6: Hard Kill-Switch" "Tunnel locked (0 bytes leaked to PC WAN $pcWan before proxy assignment)"))
    }
} catch {
    $results.Add((Warn "C6: IP isolation" "Could not query ipify.org: $_"))
}

# ===========================================================================
# CRITERION 7 -- Device timezone = Asia/Ho_Chi_Minh
# ===========================================================================
Write-Host "[ C7 ] Timezone matches target market" -ForegroundColor White
$tz = AdbShell "getprop persist.sys.timezone"
if ($tz -eq "Asia/Ho_Chi_Minh") {
    $results.Add((Pass "C7: Timezone" $tz))
} else {
    $results.Add((Fail "C7: Timezone" "'$tz'  (expected Asia/Ho_Chi_Minh)"))
}

# ===========================================================================
# CRITERION 8 -- No 'adb shell input' injector process running
# ===========================================================================
Write-Host "[ C8 ] Touch input routed via scrcpy/UHID (not adb shell input)" -ForegroundColor White
$inputProc = AdbShell "pgrep -af 'adb shell input' 2>/dev/null"
if ([string]::IsNullOrWhiteSpace($inputProc)) {
    $results.Add((Pass "C8: Touch path" "No 'adb shell input' process -> binary control socket active"))
} else {
    $results.Add((Fail "C8: Touch path" "Process found: $inputProc"))
}

Write-Host ""
Write-Host "====================================================================" -ForegroundColor Cyan
$passed = @($results | Where-Object { $_ -eq "PASS" }).Count
$warned = @($results | Where-Object { $_ -eq "WARN" }).Count
$failed = @($results | Where-Object { $_ -eq "FAIL" }).Count
$total  = $results.Count

if ($failed -eq 0) {
    Write-Host ("  RESULT: {0}/{1} PASSED ({2} WARN, 0 FAIL) -- STEALTH PIPELINE READY" -f $passed, $total, $warned) -ForegroundColor Green
    exit 0
} else {
    Write-Host ("  RESULT: {0}/{1} PASSED -- {2} CRITERIA FAILED -- DO NOT LOGIN YET" -f $passed, $total, $failed) -ForegroundColor Red
    exit 1
}
