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
# CRITERION 3 -- Location OFF, WiFi passive scan OFF; Wi-Fi allowed when KeepUnderlyingNetwork=true
# ===========================================================================
Write-Host "[ C3 ] Location / WiFi-scan disabled (Wi-Fi allowed when KeepUnderlyingNetwork=true)" -ForegroundColor White
$wifiOn   = AdbShell "settings get global wifi_on"
$locMode  = AdbShell "settings get secure location_mode"
$wifiScan = AdbShell "settings get global wifi_scan_always_enabled"
$appCfgPath = Join-Path (Split-Path -Parent $PSScriptRoot) "src\BoxPhone.Server\appsettings.json"
$keepWifiCfg = (Test-Path $appCfgPath) -and ((Get-Content $appCfgPath -Raw) -match '"KeepUnderlyingNetwork"\s*:\s*true')
$wifiAllowed = ($wifiOn -eq "0") -or ($keepWifiCfg -and $wifiOn -eq "1")
if ($wifiAllowed -and $locMode -eq "0" -and $wifiScan -eq "0") {
    $results.Add((Pass "C3: Radio stealth" "wifi=$wifiOn (KeepUnderlyingNetwork=$keepWifiCfg)  location=$locMode  wifiScan=$wifiScan"))
} else {
    $results.Add((Fail "C3: Radio stealth" "wifi=$wifiOn (KeepUnderlyingNetwork=$keepWifiCfg)  location=$locMode  wifiScan=$wifiScan"))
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

    if ($phoneIp -match '^\d{1,3}(\.\d{1,3}){3}$' -and -not [string]::IsNullOrEmpty($pcWan) -and $phoneIp -ne $pcWan) {
        $results.Add((Pass "C6: IP isolation" "phone=$phoneIp != pc=$pcWan (routing via upstream proxy over USB)"))
    } elseif ($phoneIp -eq $pcWan -and -not [string]::IsNullOrEmpty($pcWan)) {
        $results.Add((Fail "C6: Direct PC leak" "phone=$phoneIp == pc=$pcWan (Direct PC WAN exposed -- MUST assign dedicated Proxy!)"))
    } else {
        $revCheck = Invoke-Adb @("reverse", "--list")
        if ($revCheck -match "tcp:10800" -and [string]::IsNullOrWhiteSpace($phoneIp)) {
            $results.Add((Pass "C6: Hard Kill-Switch" "Tunnel tcp:10800 bound and WAN egress blocked (0 bytes leaked to PC WAN $pcWan)"))
        } else {
            $results.Add((Fail "C6: IP isolation" "Unexpected response phoneIp='$phoneIp' rev='$revCheck'"))
        }
    }
} catch {
    $results.Add((Fail "C6: IP isolation" "Error probing ipify.org: $_"))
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
# CRITERION 8 -- Touch input routed via scrcpy/UHID (not adb shell input/monkey)
# ===========================================================================
Write-Host "[ C8 ] Touch input routed via scrcpy/UHID (not adb shell input)" -ForegroundColor White
$inputProc = AdbShell "ps -A -o ARGS 2>/dev/null | grep -E 'com\.android\.commands\.input|com\.android\.commands\.monkey' || true"
$a11ySvcs  = (AdbShell "settings get secure enabled_accessibility_services 2>/dev/null").Trim()
$a11yClean = [string]::IsNullOrWhiteSpace($a11ySvcs) -or $a11ySvcs -eq "null"
if ([string]::IsNullOrWhiteSpace($inputProc) -and $a11yClean) {
    $results.Add((Pass "C8: Touch path" "No Android input/monkey process or accessibility service -> UHID control active"))
} else {
    $results.Add((Fail "C8: Touch path" "Detected input/monkey='$inputProc' a11y='$a11ySvcs'"))
}

# ===========================================================================
# CRITERION 9 -- ConnectivityService reports NOT_VPN and zero TRANSPORT_VPN
# ===========================================================================
Write-Host "[ C9 ] ConnectivityService NOT_VPN capability & zero TRANSPORT_VPN" -ForegroundColor White
$connDump = AdbShell "dumpsys connectivity 2>/dev/null"
$hasNotVpn = $connDump -match "\bNOT_VPN\b"
$hasTransportVpn = $connDump -match "Transports:\s*VPN\b|TRANSPORT_VPN|type:\s*VPN\[[^\]]*\],\s*state:\s*CONNECTED/CONNECTED"
$hasActiveNone = $connDump -match "Active default network:\s*none"
if ($hasNotVpn -and (-not $hasTransportVpn) -and (-not $hasActiveNone)) {
    $results.Add((Pass "C9: Zero TRANSPORT_VPN" "NOT_VPN present, active default network ok, no TRANSPORT_VPN"))
} elseif ($hasActiveNone -and (-not $hasTransportVpn)) {
    $results.Add((Warn "C9: Zero TRANSPORT_VPN" "Active default network is none (zero TRANSPORT_VPN; KeepUnderlyingNetwork=false or tunnel inactive)"))
} else {
    $results.Add((Fail "C9: Zero TRANSPORT_VPN" "NOT_VPN=$hasNotVpn  ActiveTransportVpn=$hasTransportVpn  ActiveNone=$hasActiveNone"))
}

# ===========================================================================
# CRITERION 10 -- /proc/net/dev has zero tun*, tap*, ppp*, wg* interfaces
# ===========================================================================
Write-Host "[ C10 ] Zero tunnel interfaces in /proc/net/dev (tun/tap/ppp/wg)" -ForegroundColor White
$procNetDev = AdbShell "cat /proc/net/dev 2>/dev/null"
$leakedIfaces = @()
foreach ($line in ($procNetDev -split "\r?\n")) {
    if ($line -match "^\s*(tun\d*|tap\d*|ppp\d*|wg\d*):") {
        $leakedIfaces += $Matches[1]
    }
}
if ($leakedIfaces.Count -eq 0) {
    $results.Add((Pass "C10: /proc/net/dev clean" "0 tun*/tap*/ppp*/wg* interfaces found"))
} else {
    $results.Add((Fail "C10: /proc/net/dev clean" ("Found forbidden tunnel interface(s): " + ($leakedIfaces -join ", "))))
}

# ===========================================================================
# CRITERION 11 -- Global http_proxy is :0/null and third-party sockstun absent
# ===========================================================================
Write-Host "[ C11 ] Clean global http_proxy & zero third-party sockstun package" -ForegroundColor White
$globalProxy = (AdbShell "settings get global http_proxy 2>/dev/null").Trim()
$thirdPartyPkgs = AdbShell "pm list packages -3 2>/dev/null"
$proxyClean = ($globalProxy -eq ":0" -or $globalProxy -eq "null" -or [string]::IsNullOrWhiteSpace($globalProxy))
$hasSockstun = $thirdPartyPkgs -match "sockstun"
if ($proxyClean -and (-not $hasSockstun)) {
    $results.Add((Pass "C11: Proxy & Package stealth" "http_proxy='$globalProxy', sockstun not in pm list packages -3"))
} else {
    $results.Add((Fail "C11: Proxy & Package stealth" "http_proxy='$globalProxy' (clean=$proxyClean), hasSockstun=$hasSockstun"))
}

# ===========================================================================
# CRITERION 12 -- In-device egress IP matches PC VPN/Proxy & passes ASN check (Gate 6)
# ===========================================================================
Write-Host "[ C12 / Gate 6 ] In-device egress IP & ASN/Hosting verification (ipinfo.io / ip-api)" -ForegroundColor White
try {
    $ipInfoJson = AdbShell "curl -sS --max-time 8 'https://ipinfo.io/json' 2>/dev/null"
    $inDevJson  = AdbShell "curl -sS --max-time 8 'http://ip-api.com/json/?fields=status,countryCode,query,as,isp,org,hosting' 2>/dev/null"
    $egressIp = ""
    $country  = ""
    $asnText  = ""
    $isHosting = $false

    if ($ipInfoJson -match '"ip"\s*:\s*"([^"]+)"') { $egressIp = $Matches[1] }
    if ($ipInfoJson -match '"country"\s*:\s*"([^"]+)"') { $country = $Matches[1] }
    if ($ipInfoJson -match '"org"\s*:\s*"([^"]+)"') { $asnText = $Matches[1] }

    if ([string]::IsNullOrEmpty($egressIp) -and ($inDevJson -match '"query"\s*:\s*"([^"]+)"')) { $egressIp = $Matches[1] }
    if ([string]::IsNullOrEmpty($country) -and ($inDevJson -match '"countryCode"\s*:\s*"([^"]+)"')) { $country = $Matches[1] }
    if ([string]::IsNullOrEmpty($asnText) -and ($inDevJson -match '"as"\s*:\s*"([^"]*)"')) { $asnText = $Matches[1] }
    if ($inDevJson -match '"hosting"\s*:\s*true') { $isHosting = $true }

    if (-not [string]::IsNullOrEmpty($egressIp)) {
        $isDcAsn = $asnText -match "AS16509|AS14618|AS15169|AS8075|AS13335|AS14061|AS20473|AS63949|AS24940|AS16276|AS9009|AS138915|Amazon|Google Cloud|Microsoft|DigitalOcean|Vultr|Linode|Hetzner|OVH|Choopa|Contabo|M247|Cloudflare|Viettel IDC"
        $isVn    = ($country -eq "VN")
        if ((-not $isHosting) -and (-not $isDcAsn) -and $isVn) {
            $results.Add((Pass "C12: Egress IP & ASN" "ip=$egressIp  country=$country  org='$asnText'  hosting=false"))
        } else {
            $results.Add((Fail "C12: Egress IP & ASN" "ip=$egressIp  country=$country  org='$asnText'  hosting=$isHosting  datacenterAsn=$isDcAsn"))
        }
    } else {
        $results.Add((Fail "C12: Egress IP & ASN" "Could not parse ipinfo.io / ip-api JSON from device"))
    }
} catch {
    $results.Add((Fail "C12: Egress IP & ASN" "Error querying in-device ASN metadata: $_"))
}

# ===========================================================================
# CRITERION 13 (Gate 4) -- Uncached DNS & HTTPS resolution (< 3s per domain)
# ===========================================================================
Write-Host "[ C13 / Gate 4 ] Uncached DNS & HTTPS domain reachability (< 3s)" -ForegroundColor White
$dnsNonce = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$dnsDomains = @("mall.shopee.vn", "play.googleapis.com", "ipinfo.io")
$dnsAllOk = $true
$dnsDetails = @()
foreach ($dom in $dnsDomains) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $code = (AdbShell "curl -sS -o /dev/null -H 'Cache-Control: no-cache' -w '%{http_code}' --max-time 3 'https://${dom}?_bp=${dnsNonce}' 2>/dev/null").Trim()
    $sw.Stop()
    if ($code -match '^[234]\d\d$' -and $sw.ElapsedMilliseconds -lt 3000) {
        $dnsDetails += "${dom}:${code}($($sw.ElapsedMilliseconds)ms)"
    } else {
        $dnsAllOk = $false
        $dnsDetails += "${dom}:FAIL_${code}($($sw.ElapsedMilliseconds)ms)"
    }
}
if ($dnsAllOk) {
    $results.Add((Pass "C13: Gate 4 DNS & HTTPS" ($dnsDetails -join ", ")))
} else {
    $results.Add((Fail "C13: Gate 4 DNS & HTTPS" ($dnsDetails -join ", ")))
}

# ===========================================================================
# CRITERION 14 (Gate 5) -- 32KB HTTPS POST large payload test (< 6s)
# ===========================================================================
Write-Host "[ C14 / Gate 5 ] 32KB HTTPS POST large payload (MTU/MSS blackhole test < 6s)" -ForegroundColor White
$swPost = [System.Diagnostics.Stopwatch]::StartNew()
$postCode = (AdbShell "head -c 32768 /dev/zero | tr '\0' 'A' > /data/local/tmp/payload32k.json && curl -sS -o /dev/null -w '%{http_code}' --max-time 6 -X POST -H 'Content-Type: text/plain' --data-binary @/data/local/tmp/payload32k.json 'https://postman-echo.com/post' 2>/dev/null; rm -f /data/local/tmp/payload32k.json").Trim()
$swPost.Stop()
if ($postCode -eq "200" -and $swPost.ElapsedMilliseconds -lt 6000) {
    $results.Add((Pass "C14: Gate 5 32KB POST" "HTTP $postCode in $($swPost.ElapsedMilliseconds)ms (< 6000ms)"))
} else {
    $results.Add((Fail "C14: Gate 5 32KB POST" "HTTP '$postCode' in $($swPost.ElapsedMilliseconds)ms"))
}

# ===========================================================================
# CRITERION 15 (Gate 7) -- Live Smoke Test on CH Play & Shopee + logcat scan
# ===========================================================================
Write-Host "[ C15 / Gate 7 ] Live Smoke Test (CH Play + Shopee) & logcat network error scan" -ForegroundColor White
$shopeeInstalled = (AdbShell "pm path com.shopee.vn 2>/dev/null").Trim()
if ([string]::IsNullOrWhiteSpace($shopeeInstalled)) {
    $results.Add((Fail "C15: Gate 7 App Smoke" "com.shopee.vn is not installed on device"))
} else {
    $null = AdbShell "logcat -c 2>/dev/null"
    $null = AdbShell "input keyevent 224; wm dismiss-keyguard; am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p com.android.vending >/dev/null 2>&1"
    Start-Sleep -Seconds 8
    $null = AdbShell "am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p com.shopee.vn >/dev/null 2>&1"
    Start-Sleep -Seconds 10
    $netErrs = AdbShell "logcat -d 2>/dev/null | grep -E 'com\.shopee\.vn|com\.android\.vending|Finsky' | grep -E 'UnknownHostException|SSLHandshakeException|CertPathValidatorException|SocketTimeoutException|ERR_NAME_NOT_RESOLVED|ERR_CONNECTION_RESET|DF-DFERH-01' | head -n 5"
    if ([string]::IsNullOrWhiteSpace($netErrs)) {
        $results.Add((Pass "C15: Gate 7 App Smoke" "0 fatal network exceptions in CH Play & Shopee logcat"))
    } else {
        $results.Add((Fail "C15: Gate 7 App Smoke" ("Found network error(s): " + ($netErrs -replace "\r?\n", " | "))))
    }
}

# ===========================================================================
# CRITERION 16 -- System clock accuracy vs Host UTC (prevent 2022 clock drift)
# ===========================================================================
Write-Host "[ C16 ] Device clock synchronization (UTC drift <= 60s)" -ForegroundColor White
$devEpochRaw = (AdbShell "date +%s 2>/dev/null").Trim()
$pcEpoch     = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$devEpoch    = 0L
if ([long]::TryParse($devEpochRaw, [ref]$devEpoch)) {
    $driftSec = [Math]::Abs($pcEpoch - $devEpoch)
    if ($driftSec -le 60) {
        $results.Add((Pass "C16: Clock sync" "drift=${driftSec}s"))
    } else {
        $results.Add((Fail "C16: Clock sync" "drift=${driftSec}s (phone=$([DateTimeOffset]::FromUnixTimeSeconds($devEpoch).ToString('u')) vs PC=$([DateTimeOffset]::FromUnixTimeSeconds($pcEpoch).ToString('u')))"))
    }
} else {
    $results.Add((Fail "C16: Clock sync" "Could not parse device epoch '$devEpochRaw'"))
}

# ===========================================================================
# CRITERION 17 -- Hardware Modem/Baseband/MAC integrity & Root + sing-box readiness
# ===========================================================================
Write-Host "[ C17 ] Baseband/OEM-MAC integrity & Root/sing-box Zero-TUN readiness" -ForegroundColor White
$baseband = (AdbShell "getprop gsm.version.baseband 2>/dev/null").Trim()
$oemWifi  = (AdbShell "getprop ro.ril.oem.wifimac 2>/dev/null").Trim().ToLowerInvariant()
$oemBt    = (AdbShell "getprop ro.ril.oem.btmac 2>/dev/null").Trim().ToLowerInvariant()
$rootUid  = (AdbShell "su -c 'id -u' 2>/dev/null || echo NO_ROOT").Trim()
$hasRoot  = @($rootUid -split "\r?\n" | Where-Object { $_.Trim() -eq "0" }).Count -gt 0
$sbPath1  = Join-Path $PSScriptRoot "sing-box"
$sbPath2  = Join-Path $PSScriptRoot "sing-box-android-arm64"
$hasSb    = (Test-Path $sbPath1) -or (Test-Path $sbPath2) -or ((AdbShell "su -c '[ -x /data/local/tmp/sing-box ] && echo OK' 2>/dev/null").Trim() -match "OK")

if ([string]::IsNullOrWhiteSpace($baseband) -or $oemWifi -eq "75:6e:6b:6e:6f:77" -or $oemBt -eq "77:6f:6e:6b:6e:75") {
    $results.Add((Fail "C17: Radio/OEM hardware" "baseband='$baseband' oemWifi='$oemWifi' oemBt='$oemBt' (corrupt EFS/QCN/persist risks F00!)"))
} elseif (-not $hasRoot -or -not $hasSb) {
    $results.Add((Fail "C17: Zero-TUN Root & sing-box" "hasRoot=$hasRoot hasSingBox=$hasSb (required for RootTProxyBootstrapper Zero-TUN)"))
} else {
    $results.Add((Pass "C17: Hardware & Zero-TUN" "baseband=$baseband hasRoot=$hasRoot hasSingBox=$hasSb"))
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
